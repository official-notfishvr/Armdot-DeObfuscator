using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitBox(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (context.Depth == 0 || context.Vm.Operands.Length > 1 || context.Vm.Operands.Length == 1 && (uint)context.Vm.Operands[0] >= (uint)context.ObjectLocals.Length)
        {
            reason = "box instruction has no stack value or has an invalid destination object slot";
            return false;
        }
        var type = context.Vm.Handler.Body.FirstOrDefault(item => item.OpCode.Code == Code.Box)?.Operand as ITypeDefOrRef;
        if (type is null)
        {
            reason = "box handler does not identify its value type";
            return false;
        }
        var valueKind = context.State[^1];
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 1, valueKind)));
        if (valueKind == StackKind.Object)
            context.Instructions.Add(Instruction.Create(OpCodes.Unbox_Any, type));
        else if (valueKind == StackKind.ManagedPointer)
            context.Instructions.Add(Instruction.Create(OpCodes.Ldobj, type));
        context.Instructions.Add(Instruction.Create(OpCodes.Box, type));
        if (context.Vm.Operands.Length == 0)
            context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(context.Depth - 1, StackKind.Object)));
        else
        {
            context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.ObjectLocals[context.Vm.Operands[0]]));
            if (context.ObjectArgumentArray is not null)
            {
                context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.ObjectArgumentArray));
                context.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4, context.Vm.Operands[0]));
                context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.ObjectLocals[context.Vm.Operands[0]]));
                context.Instructions.Add(Instruction.Create(OpCodes.Stelem_Ref));
            }
        }
        return true;
    }

    private static bool ApplyBox(VmInstruction item, List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        var type = item.Handler.Body.FirstOrDefault(instruction => instruction.OpCode.Code == Code.Box)?.Operand as ITypeDefOrRef;
        if (type is null || !TryGetStackKind(type.ToTypeSig(), out var expected) || state.Count == 0 || (state[^1] != expected && state[^1] is not (StackKind.ManagedPointer or StackKind.Object or StackKind.ValueType)))
        {
            reason = $"box operation expected {type?.FullName ?? "an identified value type"}, stack was {(state.Count == 0 ? "empty" : state[^1])}";
            return false;
        }
        if (item.Operands.Length == 0)
            state[^1] = StackKind.Object;
        else
            state.RemoveAt(state.Count - 1);
        return true;
    }
}
