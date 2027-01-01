using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitBitwiseNot(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (context.Depth == 0 || context.State[^1] is not (StackKind.Int32 or StackKind.Int64 or StackKind.NativeInt))
        {
            reason = "bitwise not needs an integer value";
            return false;
        }
        var kind = context.State[^1];
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 1, kind)));
        context.Instructions.Add(Instruction.Create(OpCodes.Not));
        context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(context.Depth - 1, kind)));
        return true;
    }

    private static bool ApplyBitwiseNot(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (state.Count == 0 || state[^1] is not (StackKind.Int32 or StackKind.Int64 or StackKind.NativeInt))
        {
            reason = "bitwise not needs an integer value";
            return false;
        }
        return true;
    }
}
