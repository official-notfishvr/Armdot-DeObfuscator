using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitLoadField(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        var field = context.Vm.Handler.Body.FirstOrDefault(instruction => instruction.OpCode.Code == Code.Ldfld)?.Operand as IField;
        if (field is null || context.Depth == 0 || !TryGetStackKind(field.FieldSig.Type, out var kind))
        {
            reason = "instance field load has an unsupported field or stack shape";
            return false;
        }
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 1, context.State[^1])));
        context.Instructions.Add(Instruction.Create(OpCodes.Ldfld, field));
        context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(context.Depth - 1, kind)));
        return true;
    }

    private static bool ApplyLoadField(VmInstruction item, List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        var field = item.Handler.Body.FirstOrDefault(instruction => instruction.OpCode.Code == Code.Ldfld)?.Operand as IField;
        if (field is null || state.Count == 0 || state[^1] != StackKind.Object || !TryGetStackKind(field.FieldSig.Type, out var kind))
        {
            reason = "instance field load has an unsupported receiver or type";
            return false;
        }
        state[^1] = kind;
        return true;
    }
}
