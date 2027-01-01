using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitAdd(VmEmissionContext context, out string reason)
    {
        if (context.Depth >= 2)
            return EmitNumericBinary(context, OpCodes.Add, out reason);

        reason = string.Empty;
        if (context.Depth == 1 && context.Vm.Operands.Length == 0)
            return true;
        if (context.Depth == 0 && context.Vm.Operands.Length == 0)
            return EmitNumericBinary(context, OpCodes.Add, out reason);
        var resultKind = GetNumericHandlerKind(context.Vm.Handler);
        if (context.Depth == 0)
        {
            if (context.Vm.Operands.Length == 0)
            {
                reason = "addition has no input values";
                return false;
            }
            EmitNumericImmediate(context.Vm.Operands[0], resultKind, context.Instructions);
            if (context.Vm.Operands.Length > 1)
            {
                EmitNumericImmediate(context.Vm.Operands[1], resultKind, context.Instructions);
                context.Instructions.Add(Instruction.Create(OpCodes.Add));
            }
            context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(0, resultKind)));
            return true;
        }
        if (context.Depth == 1)
        {
            var kind = context.State[^1];
            if (kind is not (StackKind.Int32 or StackKind.Int64 or StackKind.NativeInt or StackKind.Float32 or StackKind.Float64))
            {
                reason = "immediate addition needs a numeric value";
                return false;
            }
            context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(0, kind)));
            EmitNumericImmediate(context.Vm.Operands[0], kind, context.Instructions);
            context.Instructions.Add(Instruction.Create(OpCodes.Add));
            context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(0, kind)));
            return true;
        }
        if (context.Vm.Operands.Length < 2)
        {
            reason = "addition has fewer than two immediate operands";
            return false;
        }
        EmitNumericImmediate(context.Vm.Operands[0], resultKind, context.Instructions);
        EmitNumericImmediate(context.Vm.Operands[1], resultKind, context.Instructions);
        context.Instructions.Add(Instruction.Create(OpCodes.Add));
        context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(0, resultKind)));
        return true;
    }

    private static bool ApplyAdd(VmInstruction item, List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (state.Count >= 2)
            return ApplyNumericBinary(state, Operation.Add, out reason);
        if (state.Count == 1 && item.Operands.Length == 0)
            return true;
        if (state.Count == 0 && item.Operands.Length == 0)
            return ApplyNumericBinary(state, Operation.Add, out reason);
        if (state.Count == 0)
        {
            state.Add(GetNumericHandlerKind(item.Handler));
            return true;
        }
        if (state.Count == 1)
        {
            if (state[^1] is not (StackKind.Int32 or StackKind.Int64 or StackKind.NativeInt or StackKind.Float32 or StackKind.Float64))
            {
                reason = "immediate addition needs a numeric value";
                return false;
            }
            return true;
        }
        state.Add(GetNumericHandlerKind(item.Handler));
        return true;
    }

    private static void EmitNumericImmediate(int value, StackKind kind, IList<Instruction> output)
    {
        switch (kind)
        {
            case StackKind.Int64:
                output.Add(Instruction.Create(OpCodes.Ldc_I8, (long)value));
                break;
            case StackKind.Float32:
                output.Add(Instruction.Create(OpCodes.Ldc_R4, (float)value));
                break;
            case StackKind.Float64:
                output.Add(Instruction.Create(OpCodes.Ldc_R8, (double)value));
                break;
            case StackKind.NativeInt:
                output.Add(Instruction.Create(OpCodes.Ldc_I4, value));
                output.Add(Instruction.Create(OpCodes.Conv_I));
                break;
            default:
                output.Add(Instruction.Create(OpCodes.Ldc_I4, value));
                break;
        }
    }

    private static StackKind GetNumericHandlerKind(Handler handler) =>
        handler.Body.Any(instruction => instruction.OpCode.Code is Code.Ldind_R8 or Code.Stind_R8) ? StackKind.Float64
        : handler.Body.Any(instruction => instruction.OpCode.Code is Code.Ldind_R4 or Code.Stind_R4) ? StackKind.Float32
        : handler.Body.Any(instruction => instruction.OpCode.Code is Code.Ldind_I8 or Code.Stind_I8) ? StackKind.Int64
        : StackKind.Int32;
}
