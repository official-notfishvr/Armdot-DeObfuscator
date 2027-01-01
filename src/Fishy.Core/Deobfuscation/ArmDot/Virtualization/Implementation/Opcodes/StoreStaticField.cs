using System;
using System.Collections.Generic;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitStoreStaticField(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        var field = context.Vm.Handler.Body.FirstOrDefault(instruction => instruction.OpCode.Code == Code.Stsfld)?.Operand as IField;
        if (field is null || context.Depth == 0 || !TryGetStackKind(field.FieldSig.Type, out var kind))
        {
            reason = "static field store has an unsupported value or type";
            return false;
        }
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 1, context.State[^1])));
        context.Instructions.Add(Instruction.Create(OpCodes.Stsfld, field));
        return true;
    }

    private static bool ApplyStoreStaticField(VmInstruction item, List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        var field = item.Handler.Body.FirstOrDefault(instruction => instruction.OpCode.Code == Code.Stsfld)?.Operand as IField;
        if (field is null || !TryGetStackKind(field.FieldSig.Type, out var kind) || state.Count == 0 || state[^1] != kind)
        {
            reason = "static field store has an unsupported value or type";
            return false;
        }
        state.RemoveAt(state.Count - 1);
        return true;
    }
}
