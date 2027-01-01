using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitLoadStaticFieldAddress(VmInstruction vm, IReadOnlyList<StackKind> state, Func<int, StackKind, Local> stackLocal, IList<Instruction> output, out string reason)
    {
        reason = string.Empty;
        var hasField = vm.CallTarget is not null && TryGetDirectAddressTarget(vm.CallTarget, out var field) || TryResolveStaticDataField(vm.Handler, out field);
        if (state.Count == 0 || !hasField)
        {
            reason = "static-data dispatcher target or replacement stack value could not be resolved";
            return false;
        }
        output.Add(Instruction.Create(OpCodes.Ldsflda, field));
        output.Add(Instruction.Create(OpCodes.Conv_I));
        output.Add(Instruction.Create(OpCodes.Stloc, stackLocal(state.Count - 1, StackKind.NativeInt)));
        return true;
    }

    private static bool ApplyLoadStaticFieldAddress(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (state.Count == 0)
        {
            reason = "static-data address operation has no value to replace";
            return false;
        }
        state[^1] = StackKind.NativeInt;
        return true;
    }
}
