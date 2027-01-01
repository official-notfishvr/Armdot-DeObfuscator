using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Infrastructure.Implementation;

internal sealed partial class ControlFlowGraph
{
    public static bool TryAnalyzeStackDepths(MethodDef method, out int[] entryDepths, out string failureReason)
    {
        ArgumentNullException.ThrowIfNull(method);
        entryDepths = [];
        failureReason = string.Empty;
        if (!method.HasBody || method.Body is null)
        {
            failureReason = "Method has no CIL body.";
            return false;
        }
        if (method.MethodSig is null)
        {
            failureReason = "Method has no signature.";
            return false;
        }

        var instructions = method.Body.Instructions;
        if (!TryCreateInstructionIndexMap(method, out var instructionIndexes, out failureReason))
            return false;
        var depths = Enumerable.Repeat(-1, instructions.Count).ToArray();
        entryDepths = depths;
        if (instructions.Count == 0)
        {
            failureReason = "Method body has no instructions.";
            return false;
        }

        var pending = new Queue<(int Index, int Depth)>();
        if (!Merge(0, 0))
            return SetFailure(out failureReason, "Unable to initialize method entry stack depth.");
        foreach (var handler in method.Body.ExceptionHandlers)
        {
            if (handler.FilterStart is not null && (!TryGetInstructionIndex(instructionIndexes, handler.FilterStart, out var filterStart) || !Merge(filterStart, 1)))
                return SetFailure(out failureReason, "Exception filter has an invalid or conflicting entry stack depth.");
            var handlerDepth = handler.HandlerType is ExceptionHandlerType.Catch or ExceptionHandlerType.Filter ? 1 : 0;
            if (handler.HandlerStart is not null && (!TryGetInstructionIndex(instructionIndexes, handler.HandlerStart, out var handlerStart) || !Merge(handlerStart, handlerDepth)))
                return SetFailure(out failureReason, "Exception handler has an invalid or conflicting entry stack depth.");
        }

        while (pending.Count != 0)
        {
            var (index, depth) = pending.Dequeue();
            var instruction = instructions[index];
            if (!TryGetStackDelta(instruction, method, out var pop, out var push) || depth < pop)
                return SetFailure(out failureReason, $"Unsupported or invalid stack behavior at IL_{index:X4} ({instruction.OpCode.Code}).");

            var nextDepth = depth - pop + push;
            var code = instruction.OpCode.Code;
            if (code is Code.Leave or Code.Leave_S)
            {
                if (instruction.Operand is not Instruction leaveTarget || !TryGetInstructionIndex(instructionIndexes, leaveTarget, out var leaveTargetIndex) || !Merge(leaveTargetIndex, 0))
                    return SetFailure(out failureReason, $"Invalid leave target or stack depth at IL_{index:X4}.");
                continue;
            }
            if (code is Code.Ret or Code.Throw or Code.Rethrow or Code.Endfinally or Code.Endfilter or Code.Jmp)
            {
                if ((code == Code.Ret && nextDepth != 0) || (code == Code.Throw && nextDepth != 0) || ((code is Code.Rethrow or Code.Endfinally or Code.Jmp) && depth != 0) || (code == Code.Endfilter && nextDepth != 0))
                    return SetFailure(out failureReason, $"Invalid terminal stack depth at IL_{index:X4} ({code}).");
                continue;
            }
            if (IsUnconditionalBranch(code))
            {
                if (instruction.Operand is not Instruction target || !TryGetInstructionIndex(instructionIndexes, target, out var targetIndex) || !Merge(targetIndex, nextDepth))
                    return SetFailure(out failureReason, $"Invalid branch target or stack merge at IL_{index:X4}.");
                continue;
            }
            if (IsConditionalBranch(code))
            {
                if (instruction.Operand is not Instruction target || !TryGetInstructionIndex(instructionIndexes, target, out var targetIndex) || !Merge(targetIndex, nextDepth) || index + 1 >= instructions.Count || !Merge(index + 1, nextDepth))
                    return SetFailure(out failureReason, $"Invalid conditional branch target or stack merge at IL_{index:X4}.");
                continue;
            }
            if (code == Code.Switch)
            {
                if (instruction.Operand is not Instruction[] targets)
                    return SetFailure(out failureReason, $"Switch instruction at IL_{index:X4} has no target array.");
                foreach (var target in targets)
                    if (!TryGetInstructionIndex(instructionIndexes, target, out var targetIndex) || !Merge(targetIndex, nextDepth))
                        return SetFailure(out failureReason, $"Invalid switch target or stack merge at IL_{index:X4}.");
            }
            if (index + 1 >= instructions.Count || !Merge(index + 1, nextDepth))
                return SetFailure(out failureReason, $"Invalid fallthrough or stack merge after IL_{index:X4}.");
        }
        return true;

        bool Merge(int index, int depth)
        {
            if (index < 0 || index >= instructions.Count || depth < 0)
                return false;
            if (depths[index] >= 0)
                return depths[index] == depth;
            depths[index] = depth;
            pending.Enqueue((index, depth));
            return true;
        }
    }

    private static bool SetFailure(out string failureReason, string reason)
    {
        failureReason = reason;
        return false;
    }

    public static bool TryGetStackDelta(Instruction instruction, MethodDef method, out int pop, out int push)
    {
        pop = push = 0;
        if (instruction.OpCode.Code == Code.Calli)
        {
            if (instruction.Operand is not MethodSig callSite)
                return false;
            pop = callSite.Params.Count + 1 + (callSite.HasThis ? 1 : 0);
            push = callSite.RetType.ElementType == ElementType.Void ? 0 : 1;
            return true;
        }
        if (instruction.OpCode.Code == Code.Ret)
        {
            if (instruction.Operand is not null || method.MethodSig is null)
                return false;
            pop = method.MethodSig.RetType.ElementType == ElementType.Void ? 0 : 1;
            return true;
        }
        switch (instruction.OpCode.StackBehaviourPop)
        {
            case StackBehaviour.Pop0:
                break;
            case StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref:
                pop = 1;
                break;
            case StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi:
                pop = 2;
                break;
            case StackBehaviour.Popi_popi8 or StackBehaviour.Popi_popr4 or StackBehaviour.Popi_popr8:
                pop = 2;
                break;
            case StackBehaviour.Popref_popi_popi or StackBehaviour.Popref_popi_popi8 or StackBehaviour.Popref_popi_popr4 or StackBehaviour.Popref_popi_popr8 or StackBehaviour.Popref_popi_popref:
                pop = 3;
                break;
            case StackBehaviour.Varpop:
                if (instruction.Operand is not IMethod popped || popped.MethodSig is null)
                    return false;
                pop =
                    popped.MethodSig.Params.Count
                    + (
                        instruction.OpCode.Code == Code.Newobj ? 0
                        : popped.MethodSig.HasThis ? 1
                        : 0
                    );
                push = instruction.OpCode.Code == Code.Newobj || popped.MethodSig.RetType.ElementType != ElementType.Void ? 1 : 0;
                return true;
            default:
                return false;
        }
        switch (instruction.OpCode.StackBehaviourPush)
        {
            case StackBehaviour.Push0:
                break;
            case StackBehaviour.Push1 or StackBehaviour.Pushi or StackBehaviour.Pushi8 or StackBehaviour.Pushr4 or StackBehaviour.Pushr8 or StackBehaviour.Pushref:
                push = 1;
                break;
            case StackBehaviour.Push1_push1:
                push = 2;
                break;
            case StackBehaviour.Varpush:
                if (instruction.Operand is not IMethod pushed || pushed.MethodSig is null)
                    return false;
                push = instruction.OpCode.Code == Code.Newobj || pushed.MethodSig.RetType.ElementType != ElementType.Void ? 1 : 0;
                break;
            default:
                return false;
        }
        return true;
    }
}
