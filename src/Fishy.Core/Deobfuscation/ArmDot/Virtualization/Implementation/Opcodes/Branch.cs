using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitBranch(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (context.Vm.Operands.Length == 0 || !context.Labels.TryGetValue(context.Vm.Operands[0], out var target))
        {
            reason = $"branch target {(context.Vm.Operands.Length == 0 ? "<missing>" : context.Vm.Operands[0])} is not an instruction boundary";
            return false;
        }
        context.Instructions.Add(Instruction.Create(OpCodes.Br, target));
        return true;
    }

    private static bool ApplyBranch(out string reason)
    {
        reason = string.Empty;
        return true;
    }
}
