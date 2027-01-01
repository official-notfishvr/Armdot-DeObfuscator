using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Infrastructure.Implementation;

internal sealed partial class ControlFlowGraph
{
    public static bool TryCreateInstructionIndexMap(MethodDef method, out IReadOnlyDictionary<Instruction, int> indexes, out string failureReason)
    {
        ArgumentNullException.ThrowIfNull(method);
        indexes = new Dictionary<Instruction, int>();
        failureReason = string.Empty;
        if (!method.HasBody || method.Body is null)
        {
            failureReason = "Method has no CIL body.";
            return false;
        }

        return TryCreateInstructionIndexMap(method.Body.Instructions, out indexes, out failureReason);
    }

    public static bool TryCreateInstructionIndexMap(IList<Instruction> instructions, out IReadOnlyDictionary<Instruction, int> indexes, out string failureReason)
    {
        ArgumentNullException.ThrowIfNull(instructions);
        indexes = new Dictionary<Instruction, int>();
        failureReason = string.Empty;
        var result = new Dictionary<Instruction, int>(instructions.Count);
        for (var index = 0; index < instructions.Count; index++)
        {
            var instruction = instructions[index];
            if (!result.TryAdd(instruction, index))
            {
                failureReason = $"Instruction at IL_{index:X4} occurs more than once in the method body.";
                return false;
            }
        }
        indexes = result;
        return true;
    }

    public static bool TryGetInstructionIndex(IReadOnlyDictionary<Instruction, int> indexes, Instruction? instruction, out int index)
    {
        ArgumentNullException.ThrowIfNull(indexes);
        index = -1;
        return instruction is not null && indexes.TryGetValue(instruction, out index);
    }

    public static bool IsInstructionInRange(IReadOnlyDictionary<Instruction, int> indexes, int instructionIndex, Instruction? start, Instruction? end, int instructionCount)
    {
        ArgumentNullException.ThrowIfNull(indexes);
        if (start is null || !indexes.TryGetValue(start, out var startIndex))
            return false;
        var endIndex =
            end is null ? instructionCount
            : indexes.TryGetValue(end, out var value) ? value
            : -1;
        return endIndex >= startIndex && instructionIndex >= startIndex && instructionIndex < endIndex;
    }

    public static bool TryCollectBranchTargets(MethodDef method, out IReadOnlySet<Instruction> targets, out string failureReason)
    {
        targets = new HashSet<Instruction>();
        failureReason = string.Empty;
        if (!method.HasBody || method.Body is null)
        {
            failureReason = "Method has no CIL body.";
            return false;
        }

        var instructions = method.Body.Instructions;
        var instructionsInBody = instructions.ToHashSet();
        var result = new HashSet<Instruction>();
        for (var index = 0; index < instructions.Count; index++)
        {
            var instruction = instructions[index];
            if (instruction.OpCode.Code == Code.Switch)
            {
                if (instruction.Operand is not Instruction[] switchTargets)
                {
                    failureReason = $"Switch instruction at IL_{index:X4} has no target array.";
                    return false;
                }
                foreach (var target in switchTargets)
                {
                    if (target is null || !instructionsInBody.Contains(target))
                    {
                        failureReason = $"Switch instruction at IL_{index:X4} targets an instruction outside the method body.";
                        return false;
                    }
                    result.Add(target);
                }
            }
            else if (IsConditionalBranch(instruction.OpCode.Code) || IsUnconditionalBranch(instruction.OpCode.Code))
            {
                if (instruction.Operand is not Instruction target || !instructionsInBody.Contains(target))
                {
                    failureReason = $"Branch at IL_{index:X4} has a missing or external target.";
                    return false;
                }
                result.Add(target);
            }
        }

        targets = result;
        return true;
    }

    public static IReadOnlySet<Instruction> GetExceptionRegionBoundaries(MethodDef method)
    {
        ArgumentNullException.ThrowIfNull(method);
        if (!method.HasBody || method.Body is null)
            return new HashSet<Instruction>();

        var boundaries = new HashSet<Instruction>();
        foreach (var handler in method.Body.ExceptionHandlers)
        {
            Add(handler.TryStart);
            Add(handler.TryEnd);
            Add(handler.HandlerStart);
            Add(handler.HandlerEnd);
            Add(handler.FilterStart);
        }
        return boundaries;

        void Add(Instruction? instruction)
        {
            if (instruction is not null)
                boundaries.Add(instruction);
        }
    }

    public static bool IsInExceptionRegion(MethodDef method, int instructionIndex)
    {
        ArgumentNullException.ThrowIfNull(method);
        if (!TryCreateInstructionIndexMap(method, out var indexes, out _))
            return false;
        return IsInExceptionRegion(method, instructionIndex, indexes);
    }

    public static bool IsInExceptionRegion(MethodDef method, int instructionIndex, IReadOnlyDictionary<Instruction, int> indexes)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(indexes);
        if (!method.HasBody || method.Body is null || instructionIndex < 0 || instructionIndex >= method.Body.Instructions.Count)
            return false;
        return method.Body.ExceptionHandlers.Any(handler =>
            IsInstructionInRange(indexes, instructionIndex, handler.TryStart, handler.TryEnd, method.Body.Instructions.Count)
            || IsInstructionInRange(indexes, instructionIndex, handler.HandlerStart, handler.HandlerEnd, method.Body.Instructions.Count)
            || handler.FilterStart is not null && IsInstructionInRange(indexes, instructionIndex, handler.FilterStart, handler.HandlerStart, method.Body.Instructions.Count)
        );
    }

    public static bool IsConditionalBranch(Code code) =>
        code
            is Code.Brfalse
                or Code.Brfalse_S
                or Code.Brtrue
                or Code.Brtrue_S
                or Code.Beq
                or Code.Beq_S
                or Code.Bne_Un
                or Code.Bne_Un_S
                or Code.Bge
                or Code.Bge_S
                or Code.Bge_Un
                or Code.Bge_Un_S
                or Code.Bgt
                or Code.Bgt_S
                or Code.Bgt_Un
                or Code.Bgt_Un_S
                or Code.Ble
                or Code.Ble_S
                or Code.Ble_Un
                or Code.Ble_Un_S
                or Code.Blt
                or Code.Blt_S
                or Code.Blt_Un
                or Code.Blt_Un_S;

    public static bool IsUnconditionalBranch(Code code) => code is Code.Br or Code.Br_S;

    public static bool IsPrefix(Instruction instruction) => instruction.OpCode.Code is Code.Constrained or Code.No or Code.Readonly or Code.Tailcall or Code.Unaligned or Code.Volatile;

    public static bool IsControlTransfer(Instruction instruction) => IsBlockTerminator(instruction);

    public static bool IsBlockTerminator(Instruction instruction) =>
        IsConditionalBranch(instruction.OpCode.Code) || IsUnconditionalBranch(instruction.OpCode.Code) || instruction.OpCode.Code is Code.Switch or Code.Ret or Code.Throw or Code.Rethrow or Code.Leave or Code.Leave_S or Code.Jmp or Code.Endfinally or Code.Endfilter;
}
