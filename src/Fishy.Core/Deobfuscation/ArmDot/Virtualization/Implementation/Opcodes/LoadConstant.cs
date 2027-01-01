using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitLoadConstant(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (context.NextVm?.Operation == Operation.LoadUnboxedProperty)
            return true;
        if (context.Vm.Operands.Length == 0)
        {
            reason = "integer constant has no decoded operand";
            return false;
        }
        context.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4, context.Vm.Operands[0]));
        context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(context.Depth, StackKind.Int32)));
        return true;
    }

    private static bool ApplyLoadConstant(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        state.Add(StackKind.Int32);
        return true;
    }
}
