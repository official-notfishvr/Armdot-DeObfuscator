using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitLessThan(VmEmissionContext context, out string reason) => EmitNumericBinary(context, OpCodes.Clt, out reason);

    private static bool ApplyLessThan(List<StackKind> state, out string reason) => ApplyNumericBinary(state, Operation.LessThan, out reason);
}
