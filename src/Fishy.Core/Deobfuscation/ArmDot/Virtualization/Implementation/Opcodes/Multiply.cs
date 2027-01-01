using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitMultiply(VmEmissionContext context, out string reason) => EmitNumericBinary(context, OpCodes.Mul, out reason);

    private static bool ApplyMultiply(List<StackKind> state, out string reason) => ApplyNumericBinary(state, Operation.Multiply, out reason);
}
