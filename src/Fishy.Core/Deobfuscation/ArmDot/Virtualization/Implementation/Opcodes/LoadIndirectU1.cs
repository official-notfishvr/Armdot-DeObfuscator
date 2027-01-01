using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitLoadIndirectU1(IReadOnlyList<StackKind> state, Func<int, StackKind, Local> stackLocal, IList<Instruction> output, out string reason)
    {
        reason = string.Empty;
        if (state.Count == 0 || state[^1] is not (StackKind.NativeInt or StackKind.ManagedPointer))
        {
            reason = "unsigned-byte load needs a native or managed pointer";
            return false;
        }
        output.Add(Instruction.Create(OpCodes.Ldloc, stackLocal(state.Count - 1, state[^1])));
        output.Add(Instruction.Create(OpCodes.Ldind_U1));
        output.Add(Instruction.Create(OpCodes.Stloc, stackLocal(state.Count - 1, StackKind.Int32)));
        return true;
    }

    private static bool ApplyLoadIndirectU1(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (state.Count == 0 || state[^1] is not (StackKind.NativeInt or StackKind.ManagedPointer))
        {
            reason = "unsigned-byte load needs a native or managed pointer";
            return false;
        }
        state[^1] = StackKind.Int32;
        return true;
    }
}
