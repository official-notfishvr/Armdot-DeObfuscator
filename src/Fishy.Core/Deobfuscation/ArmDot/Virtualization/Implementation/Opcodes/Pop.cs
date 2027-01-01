using System;
using System.Collections.Generic;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitPop(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (context.Depth == 0)
        {
            reason = "stack discard has no value";
            return false;
        }
        return true;
    }

    private static bool ApplyPop(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (state.Count == 0)
        {
            reason = "stack discard has no value";
            return false;
        }
        state.RemoveAt(state.Count - 1);
        return true;
    }
}
