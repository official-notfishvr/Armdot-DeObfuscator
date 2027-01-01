using System;
using System.Collections.Generic;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitSubtract(VmEmissionContext context, out string reason) => EmitNumericBinary(context, OpCodes.Sub, out reason);

    private static bool ApplySubtract(List<StackKind> state, out string reason) => ApplyNumericBinary(state, Operation.Subtract, out reason);
}
