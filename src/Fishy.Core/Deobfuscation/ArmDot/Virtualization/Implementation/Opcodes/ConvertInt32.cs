using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitConvertInt32(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (context.Depth == 0 || context.State[^1] == StackKind.Object)
        {
            reason = "integer conversion has no numeric value";
            return false;
        }
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 1, context.State[^1])));
        context.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(context.Depth - 1, StackKind.Int32)));
        return true;
    }

    private static bool ApplyConvertInt32(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (state.Count == 0 || state[^1] == StackKind.Object)
        {
            reason = "integer conversion has no numeric value";
            return false;
        }
        state[^1] = StackKind.Int32;
        return true;
    }
}
