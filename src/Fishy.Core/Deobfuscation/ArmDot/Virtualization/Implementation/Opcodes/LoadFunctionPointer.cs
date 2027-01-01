using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitLoadFunctionPointer(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        var target = context.Vm.Handler.Body.FirstOrDefault(instruction => instruction.OpCode.Code == Code.Ldftn)?.Operand as IMethod;
        if (target is null)
        {
            reason = "function pointer handler has no target method";
            return false;
        }
        context.Instructions.Add(Instruction.Create(OpCodes.Ldftn, target));
        context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(context.Depth, StackKind.NativeInt)));
        return true;
    }

    private static bool ApplyLoadFunctionPointer(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        state.Add(StackKind.NativeInt);
        return true;
    }
}
