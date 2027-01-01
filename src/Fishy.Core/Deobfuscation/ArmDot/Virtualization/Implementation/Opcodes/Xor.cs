using System;
using System.Collections.Generic;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitXor(IReadOnlyList<StackKind> state, Func<int, StackKind, Local> stackLocal, IList<Instruction> output, out string reason)
    {
        reason = string.Empty;
        if (state.Count < 2 || state[^1] != state[^2] || state[^1] is StackKind.Object or StackKind.ValueType or StackKind.ManagedPointer)
        {
            reason = $"xor needs two compatible integer values (stack: {string.Join(",", state)})";
            return false;
        }
        output.Add(Instruction.Create(OpCodes.Ldloc, stackLocal(state.Count - 2, state[^2])));
        output.Add(Instruction.Create(OpCodes.Ldloc, stackLocal(state.Count - 1, state[^1])));
        output.Add(Instruction.Create(OpCodes.Xor));
        output.Add(Instruction.Create(OpCodes.Stloc, stackLocal(state.Count - 2, state[^2])));
        return true;
    }

    private static bool ApplyXor(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (state.Count < 2 || state[^1] != state[^2] || state[^1] is StackKind.Object or StackKind.ValueType or StackKind.ManagedPointer)
        {
            reason = $"xor needs two compatible integer values (stack: {string.Join(",", state)})";
            return false;
        }
        var result = state[^2];
        state.RemoveRange(state.Count - 2, 2);
        state.Add(result);
        return true;
    }
}
