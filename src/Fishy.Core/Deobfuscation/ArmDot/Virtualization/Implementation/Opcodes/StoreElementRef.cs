using System;
using System.Collections.Generic;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitStoreElementRef(IReadOnlyList<StackKind> state, Func<int, StackKind, Local> stackLocal, IList<Instruction> output, out string reason)
    {
        reason = string.Empty;
        if (state.Count < 3 || state[^3] != StackKind.Object || state[^2] != StackKind.Int32 || state[^1] != StackKind.Object)
        {
            reason = $"reference array store needs an object array, integer index, and object value (stack: {string.Join(",", state)})";
            return false;
        }
        output.Add(Instruction.Create(OpCodes.Ldloc, stackLocal(state.Count - 3, state[^3])));
        output.Add(Instruction.Create(OpCodes.Ldloc, stackLocal(state.Count - 2, state[^2])));
        output.Add(Instruction.Create(OpCodes.Ldloc, stackLocal(state.Count - 1, state[^1])));
        output.Add(Instruction.Create(OpCodes.Stelem_Ref));
        return true;
    }

    private static bool ApplyStoreElementRef(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (state.Count < 3 || state[^3] != StackKind.Object || state[^2] != StackKind.Int32 || state[^1] != StackKind.Object)
        {
            reason = $"reference array store needs an object array, integer index, and object value (stack: {string.Join(",", state)})";
            return false;
        }
        state.RemoveRange(state.Count - 3, 3);
        return true;
    }
}
