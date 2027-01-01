using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitLoadUnboxedProperty(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (
            context.Vm.AuxiliarySlot is not { } slot
            || (uint)slot >= (uint)context.ObjectLocals.Length
            || context.Depth == 0
            || !TryGetVmUnboxProperty(context.Vm.Handler.Body, out var type, out var getter)
            || !TryGetUnboxedPropertyReturnType(context.Vm.Handler.Body, out var returnType)
            || !TryGetStackKind(returnType, out var resultKind)
        )
        {
            reason = "unboxed property access has no valid object slot, type, or getter";
            return false;
        }
        if (context.ObjectArgumentArray is null)
            context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.ObjectLocals[slot]));
        else
        {
            context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.ObjectArgumentArray));
            context.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4, slot));
            context.Instructions.Add(Instruction.Create(OpCodes.Ldelem_Ref));
        }
        context.Instructions.Add(Instruction.Create(OpCodes.Unbox, type));
        context.Instructions.Add(Instruction.Create(OpCodes.Call, getter));
        context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(context.Depth - 1, resultKind)));
        return true;
    }

    private static bool ApplyLoadUnboxedProperty(VmInstruction item, List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        var hasGetter = TryGetVmUnboxProperty(item.Handler.Body, out _, out var getter);
        var resultKind = default(StackKind);
        var hasKind = hasGetter && TryGetUnboxedPropertyReturnType(item.Handler.Body, out var returnType) && TryGetStackKind(returnType, out resultKind);
        if (state.Count == 0 || state[^1] != StackKind.Int32 || !hasGetter || !hasKind)
        {
            reason = $"unboxed property access needs an integer object slot and a resolved getter (state=[{string.Join(',', state)}], getter={(hasGetter ? getter.FullName : "<none>")}, return={(hasGetter ? getter.MethodSig!.RetType.FullName : "<none>")}, {_lastUnboxFailure})";
            return false;
        }
        state[^1] = resultKind;
        return true;
    }
}
