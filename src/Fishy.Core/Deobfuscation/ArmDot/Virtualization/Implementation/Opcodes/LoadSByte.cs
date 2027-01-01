using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitLoadSByte(VmInstruction vm, IReadOnlyList<StackKind> state, Local[] sbyteLocals, Func<int, StackKind, Local> stackLocal, IList<Instruction> output, out string reason)
    {
        reason = string.Empty;
        if (vm.Operands.Length == 0 || (uint)vm.Operands[0] >= (uint)sbyteLocals.Length)
        {
            reason = $"sbyte local slot {(vm.Operands.Length == 0 ? "<missing>" : vm.Operands[0])} is outside the recovered locals";
            return false;
        }
        output.Add(Instruction.Create(OpCodes.Ldloc, sbyteLocals[vm.Operands[0]]));
        output.Add(Instruction.Create(OpCodes.Stloc, stackLocal(state.Count, StackKind.Int32)));
        return true;
    }

    private static bool ApplyLoadSByte(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        state.Add(StackKind.Int32);
        return true;
    }
}
