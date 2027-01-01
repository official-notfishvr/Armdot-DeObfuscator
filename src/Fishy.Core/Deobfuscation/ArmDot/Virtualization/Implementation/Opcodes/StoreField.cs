using System;
using System.Collections.Generic;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitStoreField(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        var field = context.Vm.Handler.Body.FirstOrDefault(instruction => instruction.OpCode.Code == Code.Stfld)?.Operand as IField;
        if (field is null || context.Depth < 2 || !TryGetStackKind(field.FieldSig.Type, out _))
        {
            reason = "field store has an unsupported field or stack shape";
            return false;
        }
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 2, context.State[^2])));
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 1, context.State[^1])));
        context.Instructions.Add(Instruction.Create(OpCodes.Stfld, field));
        return true;
    }

    private static bool ApplyStoreField(VmInstruction item, List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        var field = item.Handler.Body.FirstOrDefault(instruction => instruction.OpCode.Code == Code.Stfld)?.Operand as IField;
        if (field is null || !TryGetStackKind(field.FieldSig.Type, out var kind) || state.Count < 2 || state[^1] != kind || state[^2] != StackKind.Object)
        {
            reason = "field store needs an object receiver and a supported value";
            return false;
        }
        state.RemoveRange(state.Count - 2, 2);
        return true;
    }
}
