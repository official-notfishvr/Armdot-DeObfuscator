using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Infrastructure.Implementation;

internal sealed partial class ControlFlowGraph
{
    public static bool HasExplicitBranches(MethodDef method) => method.HasBody && method.Body!.Instructions.Any(instruction => IsConditionalBranch(instruction.OpCode.Code) || IsUnconditionalBranch(instruction.OpCode.Code) || instruction.OpCode.Code == Code.Switch);

    public static bool TryCreate(MethodDef method, out ControlFlowGraph graph) => TryCreate(method, 0, out graph, out _);

    public static bool TryCreate(MethodDef method, int maxBlockInstructions, out ControlFlowGraph graph) => TryCreate(method, maxBlockInstructions, out graph, out _);

    public static bool TryCreate(MethodDef method, out ControlFlowGraph graph, out string failureReason) => TryCreate(method, 0, out graph, out failureReason);

    public static bool TryCreate(MethodDef method, int maxBlockInstructions, out ControlFlowGraph graph, out string failureReason) => TryCreate(method, maxBlockInstructions, false, out graph, out failureReason);

    public static bool TryCreate(MethodDef method, int maxBlockInstructions, bool allowUnreachableBlocks, out ControlFlowGraph graph, out string failureReason) => TryCreate(method, new ControlFlowGraphOptions(maxBlockInstructions, allowUnreachableBlocks), out graph, out failureReason);

    public static bool TryCreate(MethodDef method, ControlFlowGraphOptions options, out ControlFlowGraph graph, out string failureReason)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(options);
        graph = null!;
        failureReason = string.Empty;
        if (options.TargetBlockInstructionCount < 0)
        {
            failureReason = "Target block instruction count cannot be negative.";
            return false;
        }
        if (!method.HasBody || method.Body is null)
        {
            failureReason = "Method has no CIL body.";
            return false;
        }
        if (method.Body.ExceptionHandlers.Count != 0)
        {
            failureReason = "Methods with exception regions are not supported by this graph builder.";
            return false;
        }
        if (method.MethodSig is null)
        {
            failureReason = "Method has no signature.";
            return false;
        }
        if (method.Body.Instructions.Count == 0)
        {
            failureReason = "Method body has no instructions.";
            return false;
        }

        var instructions = method.Body.Instructions;
        if (!TryCreateInstructionIndexMap(method, out var indexes, out failureReason))
            return false;

        var leaders = new SortedSet<int> { 0 };
        for (var index = 0; index < instructions.Count; index++)
        {
            var instruction = instructions[index];
            if (IsConditionalBranch(instruction.OpCode.Code) || IsUnconditionalBranch(instruction.OpCode.Code) || instruction.OpCode.Code == Code.Switch)
            {
                if (!AddBranchTargets(instruction, indexes, leaders, out failureReason))
                    return false;
            }
            else if (instruction.Operand is Instruction or Instruction[])
            {
                failureReason = $"Unexpected instruction target operand on {instruction.OpCode.Code} at IL_{index:X4}.";
                return false;
            }

            if (IsBlockTerminator(instruction) && index + 1 < instructions.Count)
                leaders.Add(index + 1);
        }

        if (options.TargetBlockInstructionCount > 0)
            AddStackSafeBoundaries(method, options.TargetBlockInstructionCount, leaders);

        var starts = leaders.ToArray();
        var blocks = new List<ControlFlowBlock>(starts.Length);
        var instructionToBlock = new Dictionary<Instruction, ControlFlowBlock>(instructions.Count);
        for (var index = 0; index < starts.Length; index++)
        {
            var end = index + 1 < starts.Length ? starts[index + 1] : instructions.Count;
            var block = new ControlFlowBlock(index, starts[index], end);
            blocks.Add(block);
            for (var instructionIndex = block.Start; instructionIndex < block.End; instructionIndex++)
                instructionToBlock[instructions[instructionIndex]] = block;
        }

        var edges = new List<ControlFlowEdge>();
        var incomingByBlock = blocks.ToDictionary(block => block, _ => new List<ControlFlowEdge>());
        foreach (var block in blocks)
        {
            var last = instructions[block.End - 1];
            if (!TryCreateEdges(last, block, blocks, instructionToBlock, out var blockEdges, out failureReason))
                return false;
            block.SetOutgoingEdges(blockEdges);
            edges.AddRange(blockEdges);
            foreach (var edge in blockEdges)
                incomingByBlock[edge.Target].Add(edge);
        }
        foreach (var block in blocks)
            block.SetIncomingEdges(incomingByBlock[block]);

        if (!ValidateStack(method, blocks, options.AllowUnreachableBlocks, options.RequireEmptyStackAtBlockBoundaries, out failureReason))
            return false;
        ComputeDominators(blocks);
        var backEdges = edges.Where(edge => edge.Target.Dominators.Contains(edge.Source)).ToArray();
        ComputeNaturalLoopDepth(blocks, backEdges);
        graph = new ControlFlowGraph(blocks, backEdges, indexes, instructionToBlock);
        return true;
    }

    private static bool AddBranchTargets(Instruction instruction, IReadOnlyDictionary<Instruction, int> indexes, ISet<int> leaders, out string failureReason)
    {
        failureReason = string.Empty;
        if (instruction.OpCode.Code == Code.Switch)
        {
            if (instruction.Operand is not Instruction[] targets)
            {
                failureReason = "Switch instruction has no target array.";
                return false;
            }
            foreach (var target in targets)
            {
                if (target is null || !indexes.TryGetValue(target, out var targetIndex))
                {
                    failureReason = "Switch instruction targets an instruction outside the method body.";
                    return false;
                }
                leaders.Add(targetIndex);
            }
            return true;
        }
        if (instruction.Operand is not Instruction branchTarget || !indexes.TryGetValue(branchTarget, out var branchIndex))
        {
            failureReason = $"Branch {instruction.OpCode.Code} has a missing or external target.";
            return false;
        }
        leaders.Add(branchIndex);
        return true;
    }

    private static void AddStackSafeBoundaries(MethodDef method, int maxBlockInstructions, ISet<int> leaders)
    {
        var instructions = method.Body!.Instructions;
        var existingLeaders = leaders.OrderBy(index => index).ToArray();
        var blockLimit = Math.Max(2, maxBlockInstructions);
        for (var leaderIndex = 0; leaderIndex < existingLeaders.Length; leaderIndex++)
        {
            var start = existingLeaders[leaderIndex];
            var end = leaderIndex + 1 < existingLeaders.Length ? existingLeaders[leaderIndex + 1] : instructions.Count;
            var depth = 0;
            var span = 0;
            for (var index = start; index < end; index++)
            {
                if (!TryGetStackDelta(instructions[index], method, out var pop, out var push) || depth < pop)
                    break;
                depth = depth - pop + push;
                span++;
                if (depth != 0 || span < blockLimit || index + 1 >= end || IsPrefix(instructions[index]) || IsPrefix(instructions[index + 1]))
                    continue;
                leaders.Add(index + 1);
                span = 0;
            }
        }
    }

    private static bool TryCreateEdges(Instruction last, ControlFlowBlock block, IReadOnlyList<ControlFlowBlock> blocks, IReadOnlyDictionary<Instruction, ControlFlowBlock> instructionToBlock, out IReadOnlyList<ControlFlowEdge> edges, out string failureReason)
    {
        failureReason = string.Empty;
        var result = new List<ControlFlowEdge>();
        var code = last.OpCode.Code;
        if (code is Code.Ret or Code.Throw or Code.Rethrow)
        {
            edges = result;
            return true;
        }
        if (code is Code.Leave or Code.Leave_S or Code.Jmp or Code.Endfinally or Code.Endfilter)
        {
            edges = [];
            failureReason = $"Control transfer {code} requires exception-region or method semantics not modeled here.";
            return false;
        }

        if (IsUnconditionalBranch(code) || IsConditionalBranch(code))
        {
            if (last.Operand is not Instruction target || !instructionToBlock.TryGetValue(target, out var targetBlock))
            {
                edges = [];
                failureReason = $"Branch {code} has no block target.";
                return false;
            }
            result.Add(new ControlFlowEdge(block, targetBlock, IsConditionalBranch(code) ? ControlFlowEdgeKind.TakenBranch : ControlFlowEdgeKind.Branch));
            if (IsConditionalBranch(code) && !AddFallthrough(ControlFlowEdgeKind.Fallthrough))
            {
                edges = [];
                failureReason = $"Block {block.Index} falls past the end of the method.";
                return false;
            }
        }
        else if (code == Code.Switch)
        {
            if (last.Operand is not Instruction[] targets)
            {
                edges = [];
                failureReason = "Switch instruction has no target array.";
                return false;
            }
            for (var caseIndex = 0; caseIndex < targets.Length; caseIndex++)
            {
                if (targets[caseIndex] is null || !instructionToBlock.TryGetValue(targets[caseIndex], out var targetBlock))
                {
                    edges = [];
                    failureReason = "Switch target is outside the method body.";
                    return false;
                }
                result.Add(new ControlFlowEdge(block, targetBlock, ControlFlowEdgeKind.SwitchCase, caseIndex));
            }
            if (!AddFallthrough(ControlFlowEdgeKind.SwitchDefault))
            {
                edges = [];
                failureReason = $"Block {block.Index} falls past the end of the method.";
                return false;
            }
        }
        else if (!AddFallthrough(ControlFlowEdgeKind.Fallthrough))
        {
            edges = [];
            failureReason = $"Block {block.Index} falls past the end of the method.";
            return false;
        }

        edges = result;
        return true;

        bool AddFallthrough(ControlFlowEdgeKind kind)
        {
            if (block.Index + 1 >= blocks.Count)
                return false;
            result.Add(new ControlFlowEdge(block, blocks[block.Index + 1], kind));
            return true;
        }
    }

    private static bool ValidateStack(MethodDef method, IReadOnlyList<ControlFlowBlock> blocks, bool allowUnreachableBlocks, bool requireEmptyStackAtBlockBoundaries, out string failureReason)
    {
        failureReason = string.Empty;
        var entryDepths = new Dictionary<ControlFlowBlock, int> { [blocks[0]] = 0 };
        var queue = new Queue<ControlFlowBlock>();
        queue.Enqueue(blocks[0]);
        while (queue.Count > 0)
        {
            var block = queue.Dequeue();
            var depth = entryDepths[block];
            block.EntryStackDepth = depth;
            for (var index = block.Start; index < block.End; index++)
            {
                var instruction = method.Body!.Instructions[index];
                if (!TryGetStackDelta(instruction, method, out var pop, out var push) || depth < pop)
                {
                    failureReason = $"Stack behavior is unsupported or invalid at IL_{index:X4} ({instruction.OpCode.Code}).";
                    return false;
                }
                depth = depth - pop + push;
            }
            block.ExitStackDepth = depth;
            if (requireEmptyStackAtBlockBoundaries && depth != 0)
            {
                failureReason = $"Block {block.Index} exits with stack depth {depth}; dispatcher edges require an empty stack.";
                return false;
            }

            foreach (var edge in block.OutgoingEdges)
            {
                var successor = edge.Target;
                if (entryDepths.TryGetValue(successor, out var knownDepth))
                {
                    if (knownDepth != depth)
                    {
                        failureReason = $"Stack depth mismatch at block {successor.Index}.";
                        return false;
                    }
                    continue;
                }
                entryDepths[successor] = depth;
                queue.Enqueue(successor);
            }
        }
        if (!allowUnreachableBlocks && entryDepths.Count != blocks.Count)
        {
            failureReason = "Method contains unreachable blocks.";
            return false;
        }
        return true;
    }

    private static void ComputeDominators(IReadOnlyList<ControlFlowBlock> blocks)
    {
        var all = blocks.ToHashSet();
        foreach (var block in blocks)
            block.SetDominators(block.Index == 0 ? [block] : all);

        bool changed;
        do
        {
            changed = false;
            foreach (var block in blocks.Skip(1))
            {
                var predecessors = block.IncomingEdges.Select(edge => edge.Source).Distinct().ToArray();
                var next = predecessors.Length == 0 ? new HashSet<ControlFlowBlock>() : new HashSet<ControlFlowBlock>(predecessors[0].Dominators);
                foreach (var predecessor in predecessors.Skip(1))
                    next.IntersectWith(predecessor.Dominators);
                next.Add(block);
                if (next.SetEquals(block.Dominators))
                    continue;
                block.SetDominators(next);
                changed = true;
            }
        } while (changed);

        foreach (var block in blocks.Skip(1))
            block.ImmediateDominator = block.Dominators.Where(candidate => !ReferenceEquals(candidate, block)).OrderByDescending(candidate => candidate.Dominators.Count).FirstOrDefault();
    }

    private static void ComputeNaturalLoopDepth(IReadOnlyList<ControlFlowBlock> blocks, IReadOnlyList<ControlFlowEdge> backEdges)
    {
        foreach (var edge in backEdges)
        {
            var loop = new HashSet<ControlFlowBlock> { edge.Target, edge.Source };
            var pending = new Stack<ControlFlowBlock>();
            if (!ReferenceEquals(edge.Source, edge.Target))
                pending.Push(edge.Source);
            while (pending.Count > 0)
            {
                var block = pending.Pop();
                if (ReferenceEquals(block, edge.Target))
                    continue;
                foreach (var predecessor in block.IncomingEdges.Select(incoming => incoming.Source))
                    if (loop.Add(predecessor) && !ReferenceEquals(predecessor, edge.Target))
                        pending.Push(predecessor);
            }
            foreach (var block in loop)
                block.LoopDepth++;
            edge.Target.IsLoopHeader = true;
        }
    }
}
