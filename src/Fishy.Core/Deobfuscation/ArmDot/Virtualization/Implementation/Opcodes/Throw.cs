using System;
using System.Collections.Generic;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitThrow(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (context.Depth == 0 || context.State[^1] != StackKind.Object)
        {
            reason = "throw handler has no exception object";
            return false;
        }
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 1, context.State[^1])));
        context.Instructions.Add(Instruction.Create(OpCodes.Throw));
        return true;
    }

    private static bool ApplyThrow(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (state.Count == 0 || state[^1] != StackKind.Object)
        {
            reason = "throw has no exception object";
            return false;
        }
        state.RemoveAt(state.Count - 1);
        return true;
    }
}
