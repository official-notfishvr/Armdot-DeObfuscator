using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitLoadStaticField(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        var field = context.Vm.Handler.Body.FirstOrDefault(instruction => instruction.OpCode.Code == Code.Ldsfld)?.Operand as IField;
        if (field is null || !TryGetStackKind(field.FieldSig.Type, out var kind))
        {
            reason = "static field load has an unsupported field type";
            return false;
        }
        context.Instructions.Add(Instruction.Create(OpCodes.Ldsfld, field));
        context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(context.Depth, kind)));
        return true;
    }

    private static bool ApplyLoadStaticField(VmInstruction item, List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        var field = item.Handler.Body.FirstOrDefault(instruction => instruction.OpCode.Code == Code.Ldsfld)?.Operand as IField;
        if (field is null || !TryGetStackKind(field.FieldSig.Type, out var kind))
        {
            reason = "static field type is unsupported";
            return false;
        }
        state.Add(kind);
        return true;
    }
}
