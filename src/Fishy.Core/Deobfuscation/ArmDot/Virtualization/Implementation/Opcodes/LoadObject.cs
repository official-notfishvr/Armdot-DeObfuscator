using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitLoadObject(VmInstruction vm, MethodDef method, List<StackKind> state, Local[] objectLocals, Local? objectArgumentArray, IReadOnlySet<int> objectLocalSlots, Func<int, StackKind, Local> stackLocal, IList<Instruction> output, out string reason)
    {
        reason = string.Empty;
        if (vm.Operands.Length == 0 || !EmitLoadObject(method, vm.Operands[0], objectLocals, objectArgumentArray, objectLocalSlots.Contains(vm.Operands[0]), output))
        {
            reason = $"object slot {(vm.Operands.Length == 0 ? "<missing>" : vm.Operands[0])} is outside the recovered arguments and locals";
            return false;
        }
        output.Add(Instruction.Create(OpCodes.Stloc, stackLocal(state.Count, StackKind.Object)));
        return true;
    }

    private static bool ApplyLoadObject(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        state.Add(StackKind.Object);
        return true;
    }
}
