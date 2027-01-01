using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitLoadFloat64(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (context.Vm.Operands.Length != 2)
        {
            reason = "64-bit floating-point constant has an unsupported encoded width";
            return false;
        }
        var bits = unchecked((long)(uint)context.Vm.Operands[0] | ((long)(uint)context.Vm.Operands[1] << 32));
        context.Instructions.Add(Instruction.Create(OpCodes.Ldc_R8, BitConverter.Int64BitsToDouble(bits)));
        context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(context.Depth, StackKind.Float64)));
        return true;
    }

    private static bool ApplyLoadFloat64(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        state.Add(StackKind.Float64);
        return true;
    }

    private static bool EmitLoadDouble(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (context.Vm.Operands.Length != 1 || (uint)context.Vm.Operands[0] >= (uint)context.DoubleLocals.Length)
        {
            reason = "double local load has an invalid slot";
            return false;
        }
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.DoubleLocals[context.Vm.Operands[0]]));
        context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(context.Depth, StackKind.Float64)));
        return true;
    }

    private static bool ApplyLoadDouble(VmInstruction item, List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (item.Operands.Length != 1 || item.Operands[0] < 0)
        {
            reason = "double local load has an invalid slot";
            return false;
        }
        state.Add(StackKind.Float64);
        return true;
    }

    private static bool EmitStoreDouble(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (context.Vm.Operands.Length != 1 || (uint)context.Vm.Operands[0] >= (uint)context.DoubleLocals.Length || context.Depth == 0 || context.State[^1] != StackKind.Float64)
        {
            reason = "double local store has an invalid slot or no floating-point value";
            return false;
        }
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 1, StackKind.Float64)));
        context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.DoubleLocals[context.Vm.Operands[0]]));
        return true;
    }

    private static bool ApplyStoreDouble(VmInstruction item, List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (item.Operands.Length != 1 || item.Operands[0] < 0 || state.Count == 0 || state[^1] != StackKind.Float64)
        {
            reason = "double local store has an invalid slot or no floating-point value";
            return false;
        }
        state.RemoveAt(state.Count - 1);
        return true;
    }
}
