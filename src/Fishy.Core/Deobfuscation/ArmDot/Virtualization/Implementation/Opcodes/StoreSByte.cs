using System;
using System.Collections.Generic;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitStoreSByte(VmInstruction vm, IReadOnlyList<StackKind> state, Local[] sbyteLocals, Func<int, StackKind, Local> stackLocal, IList<Instruction> output, out string reason)
    {
        reason = string.Empty;
        if (vm.Operands.Length == 0 || state.Count == 0 || state[^1] != StackKind.Int32 || (uint)vm.Operands[0] >= (uint)sbyteLocals.Length)
        {
            reason = $"sbyte local slot {(vm.Operands.Length == 0 ? "<missing>" : vm.Operands[0])} is outside the recovered locals or has no integer value";
            return false;
        }
        output.Add(Instruction.Create(OpCodes.Ldloc, stackLocal(state.Count - 1, StackKind.Int32)));
        output.Add(Instruction.Create(OpCodes.Stloc, sbyteLocals[vm.Operands[0]]));
        return true;
    }

    private static bool ApplyStoreSByte(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (state.Count == 0 || state[^1] != StackKind.Int32)
        {
            reason = "sbyte store has no integer value";
            return false;
        }
        state.RemoveAt(state.Count - 1);
        return true;
    }
}
