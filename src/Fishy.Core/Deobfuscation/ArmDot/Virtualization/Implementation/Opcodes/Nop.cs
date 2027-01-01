using System;
using System.Collections.Generic;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitNop(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        context.Instructions.Add(Instruction.Create(OpCodes.Nop));
        return true;
    }

    private static bool ApplyNop(out string reason)
    {
        reason = string.Empty;
        return true;
    }
}
