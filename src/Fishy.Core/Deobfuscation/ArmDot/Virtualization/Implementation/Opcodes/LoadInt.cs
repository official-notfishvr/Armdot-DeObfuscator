using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitLoadInt(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (context.Vm.Operands.Length == 0 || !EmitLoadSlot(context.Method, context.Vm.Operands[0], context.IntLocals, context.Instructions))
        {
            reason = $"integer slot {(context.Vm.Operands.Length == 0 ? "<missing>" : context.Vm.Operands[0])} is outside the recovered arguments and locals";
            return false;
        }
        context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(context.Depth, StackKind.Int32)));
        return true;
    }

    private static bool ApplyLoadInt(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        state.Add(StackKind.Int32);
        return true;
    }
}
