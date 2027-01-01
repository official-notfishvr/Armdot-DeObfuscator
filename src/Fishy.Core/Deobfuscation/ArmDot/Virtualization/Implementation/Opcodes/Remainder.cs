using System;
using System.Collections.Generic;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitRemainder(VmEmissionContext context, out string reason) => EmitNumericBinary(context, OpCodes.Rem, out reason);

    private static bool ApplyRemainder(List<StackKind> state, out string reason) => ApplyNumericBinary(state, Operation.Remainder, out reason);
}
