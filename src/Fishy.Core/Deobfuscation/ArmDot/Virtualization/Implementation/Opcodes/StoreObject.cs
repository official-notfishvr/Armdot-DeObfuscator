using System;
using System.Collections.Generic;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitStoreObject(VmInstruction vm, IReadOnlyList<StackKind> state, Local[] objectLocals, Local? objectArgumentArray, Func<int, StackKind, Local> stackLocal, IList<Instruction> output, out string reason)
    {
        reason = string.Empty;
        if (vm.Operands.Length == 0 || state.Count == 0 || state[^1] != StackKind.Object || (uint)vm.Operands[0] >= (uint)objectLocals.Length)
        {
            reason = $"object slot {(vm.Operands.Length == 0 ? "<missing>" : vm.Operands[0])} is outside the recovered locals or has no object value";
            return false;
        }
        output.Add(Instruction.Create(OpCodes.Ldloc, stackLocal(state.Count - 1, StackKind.Object)));
        output.Add(Instruction.Create(OpCodes.Stloc, objectLocals[vm.Operands[0]]));
        if (objectArgumentArray is not null)
        {
            output.Add(Instruction.Create(OpCodes.Ldloc, objectArgumentArray));
            output.Add(Instruction.Create(OpCodes.Ldc_I4, vm.Operands[0]));
            output.Add(Instruction.Create(OpCodes.Ldloc, objectLocals[vm.Operands[0]]));
            output.Add(Instruction.Create(OpCodes.Stelem_Ref));
        }
        return true;
    }

    private static bool ApplyStoreObject(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (state.Count == 0 || state[^1] != StackKind.Object)
        {
            reason = "object store has no object value";
            return false;
        }
        state.RemoveAt(state.Count - 1);
        return true;
    }
}
