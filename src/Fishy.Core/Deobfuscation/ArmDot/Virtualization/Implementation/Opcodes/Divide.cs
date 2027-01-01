using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitDivide(VmEmissionContext context, out string reason) => EmitNumericBinary(context, OpCodes.Div, out reason);

    private static bool ApplyDivide(List<StackKind> state, out string reason) => ApplyNumericBinary(state, Operation.Divide, out reason);
}
