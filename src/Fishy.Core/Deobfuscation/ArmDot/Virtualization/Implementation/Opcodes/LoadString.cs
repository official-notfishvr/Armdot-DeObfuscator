using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitLoadString(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        context.Instructions.Add(Instruction.Create(OpCodes.Ldstr, context.Vm.StringValue ?? string.Empty));
        context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(context.Depth, StackKind.Object)));
        return true;
    }

    private static bool ApplyLoadString(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        state.Add(StackKind.Object);
        return true;
    }
}
