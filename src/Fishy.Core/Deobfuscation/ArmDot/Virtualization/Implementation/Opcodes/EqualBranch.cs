using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitEqualBranch(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (context.Vm.Operands.Length < 2 || !context.Labels.TryGetValue(context.Vm.Operands[0], out var equalTarget) || !context.Labels.TryGetValue(context.Vm.Operands[1], out var notEqualTarget) || context.Depth < 1)
        {
            reason = "equality branch target or stack values are invalid";
            return false;
        }
        if (context.Depth >= 2)
            context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 2, context.State[^2])));
        else
            context.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 1, context.State[^1])));
        context.Instructions.Add(Instruction.Create(OpCodes.Beq, equalTarget));
        context.Instructions.Add(Instruction.Create(OpCodes.Br, notEqualTarget));
        return true;
    }

    private static bool ApplyEqualBranch(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (state.Count == 0 || (state.Count >= 2 && (state[^1] != state[^2] || state[^1] is StackKind.ManagedPointer or StackKind.ValueType)))
        {
            reason = "equality branch needs two comparable values";
            return false;
        }
        if (state.Count >= 2)
            state.RemoveRange(state.Count - 2, 2);
        else
            state.RemoveAt(state.Count - 1);
        return true;
    }
}
