using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Fishy.Deobfuscation.armdot;
using Fishy.Infrastructure.Implementation;
using Fishy.Processing.Api;

namespace Fishy.Deobfuscation.ArmDot.ControlFlow;

[TransformCommand("deobfuscator", "control-flow", Order = 20, Aliases = ["armdot"], IncludeInFull = true)]
public sealed class ControlFlowDeobfuscator : ITransform
{
    private const int MaximumFlattenedMethodInstructions = 300_000;
    private const int RecalculateMaxStackInstructionLimit = 100_000;
    private const int MaximumDispatcherCasesToInline = 2_048;
    private readonly List<string> _diagnostics = [];

    public string Name => "Armdot control flow";
    public IReadOnlyList<string> Diagnostics => _diagnostics;

    public int Apply(ProcessingContext context)
    {
        _diagnostics.Clear();
        var changed = 0;
        var stateMachineSimplifier = new VirtualizationDeobfuscator();
        var controlFlowMethods = context.Module.GetTypes().SelectMany(type => type.Methods).ToArray();
        var controlFlowProcessed = 0;
        foreach (var method in controlFlowMethods)
        {
            controlFlowProcessed++;
            context.ReportMethodProgress(Name, controlFlowProcessed, controlFlowMethods.Length, method.FullName);
            if (!method.HasBody)
                continue;

            var originalBody = method.Body!;
            method.Body = CloneBody(originalBody);
            var instructions = method.Body.Instructions;
            var methodChanged = 0;
            for (var index = 0; index < instructions.Count; index++)
            {
                if (instructions[index].OpCode.Code != Code.Call || instructions[index].Operand is not IMethod methodRef || methodRef.ResolveMethodDef() is not { } dispatcher)
                    continue;
                if (!TryReadDispatcher(dispatcher, out var cases, out var minimum))
                    continue;
                if (!TryInlineDispatcherCall(method, index, dispatcher, cases, minimum, out var inlined, out var reason))
                {
                    if (reason.Length > 0)
                        _diagnostics.Add($"{method.FullName}: dispatcher left intact; {reason}");
                    continue;
                }

                methodChanged += inlined;
                instructions = method.Body.Instructions;
                index = -1;
            }

            if (method.Body!.InitLocals && (methodChanged > 0 || method.Body.Instructions.Count <= 4_096))
            {
                var simplified = stateMachineSimplifier.SimplifyProvenControlFlow(method, out var simplificationReason);
                methodChanged += simplified;
                if (simplified > 0)
                    _diagnostics.Add($"{method.FullName}: {simplificationReason}");
                else if (simplificationReason.StartsWith("state-machine", StringComparison.Ordinal))
                    _diagnostics.Add($"{method.FullName}: {simplificationReason}");
            }

            if (methodChanged == 0)
            {
                method.Body = originalBody;
                continue;
            }

            if (method.Body!.Instructions.Count > MaximumFlattenedMethodInstructions)
            {
                var expandedInstructionCount = method.Body.Instructions.Count;
                method.Body = originalBody;
                _diagnostics.Add($"{method.FullName}: dispatcher expansion reverted; candidate body would contain {expandedInstructionCount} instructions (limit {MaximumFlattenedMethodInstructions})");
                continue;
            }

            if (!HasValidStackDepths(method, out var verifiedMaxStack, out var stackFailure))
            {
                method.Body = originalBody;
                _diagnostics.Add($"{method.FullName}: dispatcher expansion reverted; stack/control-flow validation failed: {stackFailure}");
                continue;
            }

            if (method.Body.Instructions.Count > RecalculateMaxStackInstructionLimit)
            {
                if (verifiedMaxStack > ushort.MaxValue)
                {
                    method.Body = originalBody;
                    _diagnostics.Add($"{method.FullName}: dispatcher expansion reverted; verified max stack {verifiedMaxStack} exceeds the CIL limit");
                    continue;
                }
                method.Body.MaxStack = (ushort)verifiedMaxStack;
                method.Body.KeepOldMaxStack = true;
            }

            changed += methodChanged;
        }

        return changed;
    }

    internal static bool HasValidStackDepths(MethodDef method, out int maxStack, out string reason)
    {
        maxStack = 0;
        reason = string.Empty;
        var body = method.Body!;
        var instructions = body.Instructions;
        if (instructions.Count == 0)
            return true;

        var indexes = instructions.Select((instruction, index) => (instruction, index)).ToDictionary(pair => pair.instruction, pair => pair.index);
        var depths = new int?[instructions.Count];
        var pending = new Queue<int>();
        var failureReason = string.Empty;
        if (!Seed(0, 0))
        {
            reason = failureReason;
            return false;
        }
        foreach (var handler in body.ExceptionHandlers)
        {
            if (handler.HandlerStart is not null && indexes.TryGetValue(handler.HandlerStart, out var handlerStart))
            {
                var stackDepth = handler.HandlerType is ExceptionHandlerType.Catch or ExceptionHandlerType.Filter ? 1 : 0;
                if (!Seed(handlerStart, stackDepth))
                {
                    reason = failureReason;
                    return false;
                }
            }
            if (handler.FilterStart is not null && indexes.TryGetValue(handler.FilterStart, out var filterStart) && !Seed(filterStart, 1))
            {
                reason = failureReason;
                return false;
            }
        }

        while (pending.Count > 0)
        {
            var index = pending.Dequeue();
            var instruction = instructions[index];
            var depth = depths[index]!.Value;
            maxStack = Math.Max(maxStack, depth);
            if (instruction.OpCode.Code is Code.Leave or Code.Leave_S)
            {
                if (!SeedTarget(instruction, 0))
                {
                    reason = failureReason;
                    return false;
                }
                continue;
            }
            if (instruction.OpCode.Code is Code.Stelem or Code.Stelem_Ref or Code.Stelem_I or Code.Stelem_I1 or Code.Stelem_I2 or Code.Stelem_I4 or Code.Stelem_I8 or Code.Stelem_R4 or Code.Stelem_R8)
            {
                if (depth < 3)
                {
                    reason = $"invalid stack input at IL_{instruction.Offset:X4} ({instruction.OpCode}) with depth {depth}";
                    return false;
                }
                if (index + 1 < instructions.Count && !Seed(index + 1, depth - 3))
                {
                    reason = failureReason;
                    return false;
                }
                continue;
            }
            if (!ControlFlowGraph.TryGetStackDelta(instruction, method, out var pop, out var push) || depth < pop)
            {
                reason = $"invalid stack input at IL_{instruction.Offset:X4} ({instruction.OpCode}) with depth {depth}";
                return false;
            }

            var nextDepth = depth - pop + push;
            maxStack = Math.Max(maxStack, nextDepth);
            switch (instruction.OpCode.FlowControl)
            {
                case FlowControl.Branch:
                    if (!SeedTarget(instruction, nextDepth))
                    {
                        reason = failureReason;
                        return false;
                    }
                    break;
                case FlowControl.Cond_Branch:
                    if (!SeedTargets(instruction, nextDepth) || index + 1 < instructions.Count && !Seed(index + 1, nextDepth))
                    {
                        reason = failureReason;
                        return false;
                    }
                    break;
                case FlowControl.Return:
                case FlowControl.Throw:
                    if (nextDepth != 0 && instruction.OpCode.Code != Code.Endfilter)
                    {
                        reason = $"terminal instruction IL_{instruction.Offset:X4} ({instruction.OpCode}) leaves stack depth {nextDepth}";
                        return false;
                    }
                    break;
                default:
                    if (index + 1 < instructions.Count && !Seed(index + 1, nextDepth))
                        return false;
                    if (index + 1 == instructions.Count && nextDepth != 0)
                    {
                        reason = $"method falls through with stack depth {nextDepth}";
                        return false;
                    }
                    break;
            }
        }

        return true;

        bool SeedTarget(Instruction instruction, int depth)
        {
            if (instruction.Operand is not Instruction target || !indexes.TryGetValue(target, out var targetIndex))
            {
                failureReason = $"invalid branch target at IL_{instruction.Offset:X4}";
                return false;
            }
            return Seed(targetIndex, depth);
        }

        bool SeedTargets(Instruction instruction, int depth)
        {
            if (instruction.OpCode.Code == Code.Switch)
            {
                if (instruction.Operand is not Instruction[] targets)
                {
                    failureReason = $"invalid switch targets at IL_{instruction.Offset:X4}";
                    return false;
                }
                foreach (var target in targets)
                    if (!indexes.TryGetValue(target, out var targetIndex) || !Seed(targetIndex, depth))
                    {
                        failureReason = $"invalid switch target at IL_{instruction.Offset:X4}: {(indexes.ContainsKey(target) ? $"stack conflict at IL_{target.Offset:X4}" : $"missing target IL_{target.Offset:X4} ({target.OpCode})")}";
                        return false;
                    }
                return true;
            }
            return SeedTarget(instruction, depth);
        }

        bool Seed(int index, int depth)
        {
            if ((uint)index >= (uint)instructions.Count)
            {
                failureReason = $"control flow targets invalid instruction index {index}";
                return false;
            }
            if (depths[index] is int priorDepth)
            {
                if (priorDepth != depth)
                {
                    failureReason = $"stack depth mismatch at IL_{instructions[index].Offset:X4}: {priorDepth} versus {depth}";
                    return false;
                }
                return true;
            }
            depths[index] = depth;
            pending.Enqueue(index);
            return true;
        }
    }

    private static CilBody CloneBody(CilBody source)
    {
        var clone = new CilBody
        {
            InitLocals = source.InitLocals,
            MaxStack = source.MaxStack,
            KeepOldMaxStack = source.KeepOldMaxStack,
        };
        var locals = new Dictionary<Local, Local>();
        foreach (var local in source.Variables)
        {
            var copied = new Local(local.Type);
            clone.Variables.Add(copied);
            locals[local] = copied;
        }

        var instructions = new Dictionary<Instruction, Instruction>();
        foreach (var instruction in source.Instructions)
        {
            var copied = instruction.Clone();
            clone.Instructions.Add(copied);
            instructions[instruction] = copied;
        }
        foreach (var instruction in source.Instructions)
        {
            var copied = instructions[instruction];
            if (instruction.Operand is Local local)
                copied.Operand = locals[local];
            else if (instruction.Operand is Instruction target)
                copied.Operand = instructions[target];
            else if (instruction.Operand is Instruction[] targets)
                copied.Operand = targets.Select(target => instructions[target]).ToArray();
        }

        foreach (var handler in source.ExceptionHandlers)
            clone.ExceptionHandlers.Add(
                new ExceptionHandler(handler.HandlerType)
                {
                    CatchType = handler.CatchType,
                    TryStart = Map(handler.TryStart),
                    TryEnd = Map(handler.TryEnd),
                    HandlerStart = Map(handler.HandlerStart),
                    HandlerEnd = Map(handler.HandlerEnd),
                    FilterStart = Map(handler.FilterStart),
                }
            );

        return clone;

        Instruction? Map(Instruction? instruction) => instruction is null ? null : instructions[instruction];
    }

    private static bool TryReadDispatcher(MethodDef dispatcher, out SortedDictionary<int, MethodDef> cases, out int minimum)
    {
        cases = [];
        minimum = 0;
        if (!dispatcher.IsStatic || !dispatcher.HasBody || dispatcher.Body!.ExceptionHandlers.Count != 0 || dispatcher.MethodSig is null)
            return false;

        var instructions = dispatcher.Body.Instructions;
        var switchIndex = -1;
        for (var index = 0; index < instructions.Count; index++)
        {
            if (instructions[index].OpCode.Code != Code.Switch || index < 3 || instructions[index].Operand is not Instruction[] targets)
                continue;
            if (instructions[index - 1].OpCode.Code != Code.Sub || !TryGetInt(instructions[index - 2], out minimum))
                continue;
            switchIndex = index;
            var instructionIndexes = instructions.Select((instruction, instructionIndex) => (instruction, instructionIndex)).ToDictionary(pair => pair.instruction, pair => pair.instructionIndex);
            var caseBodies = targets
                .Select((target, caseIndex) => (Target: target, CaseIndex: caseIndex, Start: instructionIndexes.GetValueOrDefault(target, -1)))
                .Where(item => item.Start >= 0)
                .OrderBy(item => item.Start)
                .GroupBy(item => item.Start)
                .Select(group => (Start: group.Key, CaseIndices: group.Select(item => item.CaseIndex).ToArray()))
                .ToArray();
            for (var bodyIndex = 0; bodyIndex < caseBodies.Length; bodyIndex++)
            {
                var bodyCase = caseBodies[bodyIndex];
                var cursor = bodyCase.Start;
                var end = bodyIndex + 1 < caseBodies.Length ? caseBodies[bodyIndex + 1].Start : instructions.Count;

                for (; cursor < end; cursor++)
                {
                    var candidate = instructions[cursor];
                    if (candidate.OpCode.Code != Code.Call || candidate.Operand is not IMethod called || called.ResolveMethodDef() is not { } handler)
                        continue;
                    if (HasCompatibleHandlerSignature(dispatcher.MethodSig, handler.MethodSig))
                        foreach (var caseIndex in bodyCase.CaseIndices)
                            cases[minimum + caseIndex] = handler;
                    break;
                }
            }
            break;
        }

        return switchIndex >= 0 && cases.Count >= 1;
    }

    private static bool HasCompatibleHandlerSignature(MethodSig dispatcherSignature, MethodSig? handlerSignature)
    {
        if (handlerSignature is null || handlerSignature.Params.Count != dispatcherSignature.Params.Count - 1 || handlerSignature.RetType.FullName != dispatcherSignature.RetType.FullName)
            return false;
        for (var index = 0; index < handlerSignature.Params.Count; index++)
            if (handlerSignature.Params[index].FullName != dispatcherSignature.Params[index].FullName)
                return false;
        return true;
    }

    private static bool TryInlineDispatcherCall(MethodDef method, int callIndex, MethodDef dispatcher, SortedDictionary<int, MethodDef> cases, int minimum, out int changed, out string reason)
    {
        changed = 0;
        reason = string.Empty;
        var body = method.Body!;
        var instructions = body.Instructions;
        if (cases.Count > MaximumDispatcherCasesToInline)
            return Fail($"dispatcher has {cases.Count} cases (inline limit {MaximumDispatcherCasesToInline})", out reason);
        if (dispatcher.MethodSig is null || !dispatcher.IsStatic)
            return Fail("instance dispatcher signatures are not modeled", out reason);

        var argumentCount = dispatcher.MethodSig.Params.Count;
        if (argumentCount < 1 || dispatcher.MethodSig.Params[^1].ElementType != ElementType.I4)
            return Fail("dispatcher index parameter is not Int32", out reason);
        if (!TryFindArgumentSetup(method, callIndex, argumentCount, out var producerStart))
            return Fail("dispatcher arguments are not a straight-line stack expression", out reason);
        var producers = instructions.Skip(producerStart).Take(callIndex - producerStart).ToArray();

        var hasResult = dispatcher.MethodSig.RetType.ElementType != ElementType.Void;
        var resultIndex = callIndex + 1;
        while (resultIndex < instructions.Count && instructions[resultIndex].OpCode.Code == Code.Nop)
            resultIndex++;
        if (resultIndex >= instructions.Count || hasResult && !TryGetLocal(instructions[resultIndex], body, LocalOperation.Store, out _))
            return Fail(hasResult ? "dispatcher result is not stored in a local" : "void dispatcher has no continuation", out reason);

        var branchIndex = hasResult ? resultIndex + 1 : resultIndex;
        while (branchIndex < instructions.Count && instructions[branchIndex].OpCode.Code == Code.Nop)
            branchIndex++;
        if (branchIndex >= instructions.Count || instructions[branchIndex].OpCode.Code is not (Code.Br or Code.Br_S) || instructions[branchIndex].Operand is not Instruction loopTarget)
            return Fail("dispatcher continuation is not followed by a loop branch", out reason);

        if (cases.Values.Any(handler => !handler.IsStatic || !handler.HasBody || handler.Body!.ExceptionHandlers.Count != 0))
            return Fail("a dispatcher handler uses an instance signature or exception regions", out reason);
        var resultTarget = hasResult ? instructions[resultIndex] : instructions[branchIndex];
        if (!HasCompatibleExceptionRegions(body, producers.Concat([instructions[callIndex], resultTarget, instructions[branchIndex], loopTarget]).ToArray()))
            return Fail("dispatcher block crosses an exception-region boundary", out reason);
        if (
            body.ExceptionHandlers.Any(handler =>
                producers.Any(producer => ReferenceEquals(handler.TryStart, producer) || ReferenceEquals(handler.TryEnd, producer) || ReferenceEquals(handler.HandlerStart, producer) || ReferenceEquals(handler.HandlerEnd, producer) || ReferenceEquals(handler.FilterStart, producer))
            )
        )
            return Fail("dispatcher block starts at an exception-region boundary", out reason);

        var removed = new HashSet<Instruction>(producers) { instructions[callIndex] };
        if (removed.Any(target => IsBranchTarget(instructions, target)))
            return Fail("a branch enters the dispatcher argument setup", out reason);

        var handlerStarts = cases.Keys.ToDictionary(index => index, _ => Instruction.Create(OpCodes.Nop));
        var handlerArguments = new Local[argumentCount - 1];
        for (var index = 0; index < handlerArguments.Length; index++)
        {
            handlerArguments[index] = new Local(dispatcher.MethodSig.Params[index]);
            body.Variables.Add(handlerArguments[index]);
        }
        var indexLocal = new Local(dispatcher.MethodSig.Params[^1]);
        body.Variables.Add(indexLocal);
        var rewritten = new List<Instruction>();
        foreach (var producer in producers)
            rewritten.Add(producer.Clone());
        for (var index = argumentCount - 1; index >= 0; index--)
            rewritten.Add(Instruction.Create(OpCodes.Stloc, index == argumentCount - 1 ? indexLocal : handlerArguments[index]));
        rewritten.Add(Instruction.Create(OpCodes.Ldloc, indexLocal));
        if (minimum != 0)
        {
            rewritten.Add(Instruction.Create(OpCodes.Ldc_I4, minimum));
            rewritten.Add(Instruction.Create(OpCodes.Sub));
        }
        var maximumCase = cases.Keys.Max();
        var switchTargets = new Instruction[maximumCase - minimum + 1];
        var invalid = Instruction.Create(OpCodes.Ldnull);
        for (var index = 0; index < switchTargets.Length; index++)
            switchTargets[index] = handlerStarts.GetValueOrDefault(minimum + index, invalid);
        rewritten.Add(Instruction.Create(OpCodes.Switch, switchTargets));
        rewritten.Add(Instruction.Create(OpCodes.Br, invalid));

        foreach (var pair in cases)
        {
            rewritten.Add(handlerStarts[pair.Key]);
            if (!TryAppendHandler(method, pair.Value, handlerArguments, resultTarget, hasResult, rewritten, out reason))
                return false;
        }
        rewritten.Add(invalid);
        rewritten.Add(Instruction.Create(OpCodes.Throw));

        var firstProducerIndex = producerStart;
        var insertIndex = instructions.Take(firstProducerIndex).Count(instruction => !removed.Contains(instruction));
        foreach (var item in removed)
            instructions.Remove(item);
        for (var index = 0; index < rewritten.Count; index++)
            instructions.Insert(insertIndex + index, rewritten[index]);

        var maximumHandlerStack = cases.Values.Max(handler => (int)handler.Body!.MaxStack);
        body.MaxStack = (ushort)Math.Max((int)body.MaxStack, Math.Max(2, maximumHandlerStack));
        body.SimplifyBranches();
        changed = rewritten.Count + removed.Count + 1;
        return true;
    }

    private static bool TryFindArgumentSetup(MethodDef method, int callIndex, int argumentCount, out int startIndex)
    {
        startIndex = -1;
        var instructions = method.Body!.Instructions;
        var needed = argumentCount;
        for (var index = callIndex - 1; index >= 0 && callIndex - index <= 256; index--)
        {
            var instruction = instructions[index];
            if (instruction.OpCode.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Return or FlowControl.Throw)
                return false;
            if (!ControlFlowGraph.TryGetStackDelta(instruction, method, out var pop, out var push))
                return false;

            needed += pop - push;
            if (needed < 0)
                return false;
            if (needed == 0)
            {
                startIndex = index;
                var depth = 0;
                for (var producerIndex = startIndex; producerIndex < callIndex; producerIndex++)
                {
                    if (!ControlFlowGraph.TryGetStackDelta(instructions[producerIndex], method, out pop, out push) || depth < pop)
                        return false;
                    depth = depth - pop + push;
                }
                return depth == argumentCount;
            }
        }
        return false;
    }

    private static bool TryAppendHandler(MethodDef caller, MethodDef handler, IReadOnlyList<Local> handlerArguments, Instruction resultTarget, bool hasResult, ICollection<Instruction> output, out string reason)
    {
        reason = string.Empty;
        if (handler.MethodSig is null || handler.MethodSig.Params.Count != handlerArguments.Count)
            return Fail("handler argument count does not match the dispatcher call", out reason);

        var body = handler.Body!;
        var localMap = new Dictionary<Local, Local>();
        foreach (var local in body.Variables)
        {
            var copy = new Local(local.Type);
            caller.Body!.Variables.Add(copy);
            localMap[local] = copy;
        }
        caller.Body!.InitLocals |= body.InitLocals;

        if (body.InitLocals)
            foreach (var local in localMap.Values)
                AppendDefaultLocal(local, output);

        var clones = new Dictionary<Instruction, Instruction>();
        foreach (var instruction in body.Instructions)
            clones[instruction] = instruction.Clone();

        foreach (var instruction in body.Instructions)
        {
            var clone = clones[instruction];
            if (TryGetArgumentAccess(instruction, out var argumentIndex, out var address))
            {
                if ((uint)argumentIndex >= (uint)handlerArguments.Count)
                    return Fail("handler contains an argument outside its signature", out reason);
                clone.OpCode = address ? OpCodes.Ldloca : OpCodes.Ldloc;
                clone.Operand = handlerArguments[argumentIndex];
            }
            else if (instruction.Operand is Local local)
                clone.Operand = localMap[local];
            else if (instruction.Operand is Instruction target)
            {
                if (!clones.TryGetValue(target, out var mapped))
                    return Fail("handler branches outside its own body", out reason);
                clone.Operand = mapped;
            }
            else if (instruction.Operand is Instruction[] targets)
            {
                if (targets.Any(target => !clones.ContainsKey(target)))
                    return Fail("handler switch branches outside its own body", out reason);
                clone.Operand = targets.Select(target => clones[target]).ToArray();
            }

            if (instruction.OpCode.Code == Code.Ret)
            {
                if (hasResult && handler.MethodSig.RetType.ElementType == ElementType.Void)
                    return Fail("void dispatcher handlers cannot produce a dispatcher result", out reason);
                output.Add(Instruction.Create(OpCodes.Br, resultTarget));
            }
            else
                output.Add(clone);
        }

        return true;
    }

    private static bool HasCompatibleExceptionRegions(CilBody body, params Instruction[] instructions)
    {
        var membership = GetExceptionRegionMembership(body, instructions[0]);
        return instructions.Skip(1).All(instruction => GetExceptionRegionMembership(body, instruction).SequenceEqual(membership));
    }

    private static string[] GetExceptionRegionMembership(CilBody body, Instruction instruction)
    {
        var index = body.Instructions.IndexOf(instruction);
        var membership = new List<string>();
        for (var region = 0; region < body.ExceptionHandlers.Count; region++)
        {
            var handler = body.ExceptionHandlers[region];
            if (IsWithinRegion(body, index, handler.TryStart, handler.TryEnd))
                membership.Add($"T{region}");
            if (IsWithinRegion(body, index, handler.HandlerStart, handler.HandlerEnd))
                membership.Add($"H{region}");
            if (handler.FilterStart is not null && IsWithinRegion(body, index, handler.FilterStart, handler.HandlerStart))
                membership.Add($"F{region}");
        }
        return membership.ToArray();
    }

    private static bool IsWithinRegion(CilBody body, int index, Instruction start, Instruction? end)
    {
        var startIndex = body.Instructions.IndexOf(start);
        var endIndex = end is null ? body.Instructions.Count : body.Instructions.IndexOf(end);
        return startIndex >= 0 && endIndex >= 0 && index >= startIndex && index < endIndex;
    }

    private static void AppendDefaultLocal(Local local, ICollection<Instruction> output)
    {
        switch (local.Type.ElementType)
        {
            case ElementType.Boolean:
            case ElementType.Char:
            case ElementType.I1:
            case ElementType.U1:
            case ElementType.I2:
            case ElementType.U2:
            case ElementType.I4:
            case ElementType.U4:
                output.Add(Instruction.Create(OpCodes.Ldc_I4_0));
                output.Add(Instruction.Create(OpCodes.Stloc, local));
                break;
            case ElementType.I8:
            case ElementType.U8:
                output.Add(Instruction.Create(OpCodes.Ldc_I4_0));
                output.Add(Instruction.Create(OpCodes.Conv_I8));
                output.Add(Instruction.Create(OpCodes.Stloc, local));
                break;
            case ElementType.R4:
                output.Add(Instruction.Create(OpCodes.Ldc_R4, 0f));
                output.Add(Instruction.Create(OpCodes.Stloc, local));
                break;
            case ElementType.R8:
                output.Add(Instruction.Create(OpCodes.Ldc_R8, 0d));
                output.Add(Instruction.Create(OpCodes.Stloc, local));
                break;
            case ElementType.String:
            case ElementType.Object:
            case ElementType.Class:
            case ElementType.SZArray:
            case ElementType.Array:
                output.Add(Instruction.Create(OpCodes.Ldnull));
                output.Add(Instruction.Create(OpCodes.Stloc, local));
                break;
            default:
                output.Add(Instruction.Create(OpCodes.Ldloca, local));
                output.Add(Instruction.Create(OpCodes.Initobj, local.Type.ToTypeDefOrRef()));
                break;
        }
    }

    private static bool TryGetArgumentAccess(Instruction instruction, out int index, out bool address)
    {
        index = -1;
        address = instruction.OpCode.Code is Code.Ldarga or Code.Ldarga_S;
        if (instruction.Operand is Parameter parameter && instruction.OpCode.Code is Code.Ldarg or Code.Ldarg_S or Code.Ldarga or Code.Ldarga_S)
        {
            index = parameter.Index;
            return true;
        }

        index = instruction.OpCode.Code switch
        {
            Code.Ldarg_0 or Code.Ldarga_S when instruction.Operand is null => 0,
            Code.Ldarg_1 => 1,
            Code.Ldarg_2 => 2,
            Code.Ldarg_3 => 3,
            _ => -1,
        };
        address |= instruction.OpCode.Code is Code.Ldarga or Code.Ldarga_S;
        return index >= 0;
    }

    private static bool TryGetLocal(Instruction instruction, CilBody body, LocalOperation operation, out Local local)
    {
        local = null!;
        var code = instruction.OpCode.Code;
        var isStore = operation == LocalOperation.Store && code is Code.Stloc or Code.Stloc_S or Code.Stloc_0 or Code.Stloc_1 or Code.Stloc_2 or Code.Stloc_3;
        if (!isStore)
            return false;
        if (instruction.Operand is Local operand)
        {
            local = operand;
            return true;
        }
        var index = code switch
        {
            Code.Stloc_0 => 0,
            Code.Stloc_1 => 1,
            Code.Stloc_2 => 2,
            Code.Stloc_3 => 3,
            _ => -1,
        };
        if ((uint)index >= (uint)body.Variables.Count)
            return false;
        local = body.Variables[index];
        return true;
    }

    private static bool IsBranchTarget(IList<Instruction> instructions, Instruction target) => instructions.Any(instruction => ReferenceEquals(instruction.Operand, target) || instruction.Operand is Instruction[] targets && targets.Any(candidate => ReferenceEquals(candidate, target)));

    private static bool TryGetInt(Instruction instruction, out int value)
    {
        value = instruction.OpCode.Code switch
        {
            Code.Ldc_I4_M1 => -1,
            Code.Ldc_I4_0 => 0,
            Code.Ldc_I4_1 => 1,
            Code.Ldc_I4_2 => 2,
            Code.Ldc_I4_3 => 3,
            Code.Ldc_I4_4 => 4,
            Code.Ldc_I4_5 => 5,
            Code.Ldc_I4_6 => 6,
            Code.Ldc_I4_7 => 7,
            Code.Ldc_I4_8 => 8,
            Code.Ldc_I4_S => (sbyte)instruction.Operand!,
            Code.Ldc_I4 => (int)instruction.Operand!,
            _ => 0,
        };
        return instruction.OpCode.Code is Code.Ldc_I4_M1 or Code.Ldc_I4_0 or Code.Ldc_I4_1 or Code.Ldc_I4_2 or Code.Ldc_I4_3 or Code.Ldc_I4_4 or Code.Ldc_I4_5 or Code.Ldc_I4_6 or Code.Ldc_I4_7 or Code.Ldc_I4_8 or Code.Ldc_I4_S or Code.Ldc_I4;
    }

    private static bool Fail(string message, out string reason)
    {
        reason = message;
        return false;
    }

    private enum LocalOperation
    {
        Store,
    }
}
