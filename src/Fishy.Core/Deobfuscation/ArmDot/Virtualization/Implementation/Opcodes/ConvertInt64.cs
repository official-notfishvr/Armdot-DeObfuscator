using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitConvertInt64(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (context.Depth == 0)
        {
            reason = "64-bit integer conversion has no value";
            return false;
        }
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 1, context.State[^1])));
        context.Instructions.Add(Instruction.Create(OpCodes.Conv_I8));
        context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(context.Depth - 1, StackKind.Int64)));
        return true;
    }

    private static bool ApplyConvertInt64(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (state.Count == 0 || state[^1] == StackKind.Object)
        {
            reason = "64-bit conversion has no numeric value";
            return false;
        }
        state[^1] = StackKind.Int64;
        return true;
    }
}
