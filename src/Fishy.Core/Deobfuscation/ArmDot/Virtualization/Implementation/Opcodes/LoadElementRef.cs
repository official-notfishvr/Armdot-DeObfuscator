using System;
using System.Collections.Generic;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitLoadElementRef(IReadOnlyList<StackKind> state, Func<int, StackKind, Local> stackLocal, IList<Instruction> output, out string reason)
    {
        reason = string.Empty;
        if (state.Count < 2 || state[^2] != StackKind.Object || state[^1] != StackKind.Int32)
        {
            reason = $"reference element load needs an object array and integer index (stack: {string.Join(",", state)})";
            return false;
        }
        output.Add(Instruction.Create(OpCodes.Ldloc, stackLocal(state.Count - 2, StackKind.Object)));
        output.Add(Instruction.Create(OpCodes.Ldloc, stackLocal(state.Count - 1, StackKind.Int32)));
        output.Add(Instruction.Create(OpCodes.Ldelem_Ref));
        output.Add(Instruction.Create(OpCodes.Stloc, stackLocal(state.Count - 2, StackKind.Object)));
        return true;
    }

    private static bool ApplyLoadElementRef(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (state.Count < 2 || state[^2] != StackKind.Object || state[^1] != StackKind.Int32)
        {
            reason = $"reference element load needs an object array and integer index (stack: {string.Join(",", state)})";
            return false;
        }
        state.RemoveAt(state.Count - 1);
        return true;
    }
}
