using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitEqual(VmEmissionContext context, out string reason) => EmitNumericBinary(context, OpCodes.Ceq, out reason);

    private static bool ApplyEqual(List<StackKind> state, out string reason) => ApplyNumericBinary(state, Operation.Equal, out reason);
}
