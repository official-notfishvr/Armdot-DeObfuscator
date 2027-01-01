using System;
using System.Collections.Generic;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitStoreInt(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (context.Vm.Operands.Length == 0 || context.Depth == 0 || !EmitStoreSlot(context.Method, context.Vm.Operands[0], context.IntLocals, context.Instructions, context.StackLocal(context.Depth - 1, context.State[^1])))
        {
            reason = $"integer slot {(context.Vm.Operands.Length == 0 ? "<missing>" : context.Vm.Operands[0])} is outside the recovered arguments and locals";
            return false;
        }
        var slot = context.Vm.Operands[0];
        if (context.IntArgumentArray is not null && (uint)slot < (uint)context.IntLocals.Length)
        {
            context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.IntArgumentArray));
            context.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4, slot));
            context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.IntLocals[slot]));
            context.Instructions.Add(Instruction.Create(OpCodes.Stelem_I4));
        }
        return true;
    }

    private static bool ApplyStoreInt(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (state.Count == 0 || state[^1] != StackKind.Int32)
        {
            reason = "integer store has no integer value";
            return false;
        }
        state.RemoveAt(state.Count - 1);
        return true;
    }
}
