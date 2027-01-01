using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitDuplicate(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (context.Depth == 0)
        {
            reason = "duplicate has no value on the VM stack";
            return false;
        }
        var kind = context.State[^1];
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 1, kind)));
        context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(context.Depth, kind)));
        return true;
    }

    private static bool ApplyDuplicate(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (state.Count == 0)
        {
            reason = "duplicate has no value on the VM stack";
            return false;
        }
        state.Add(state[^1]);
        return true;
    }
}
