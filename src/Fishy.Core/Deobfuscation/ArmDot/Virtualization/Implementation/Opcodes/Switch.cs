using System;
using System.Collections.Generic;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitSwitch(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        var targets = context.Vm.Operands.Skip(1).Take(context.Vm.Operands[0]).ToArray();
        var defaultTarget = context.Vm.Operands[^1];
        if (context.Depth == 0 || targets.Length != context.Vm.Operands[0] || targets.Any(target => !context.Labels.ContainsKey(target)) || !context.Labels.ContainsKey(defaultTarget))
        {
            reason = "switch table has an invalid value stack or target boundary";
            return false;
        }
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 1, context.State[^1])));
        context.Instructions.Add(Instruction.Create(OpCodes.Switch, targets.Select(target => context.Labels[target]).ToArray()));
        context.Instructions.Add(Instruction.Create(OpCodes.Br, context.Labels[defaultTarget]));
        return true;
    }

    private static bool ApplySwitch(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (state.Count == 0 || state[^1] != StackKind.Int32)
        {
            reason = "switch needs an integer value";
            return false;
        }
        state.RemoveAt(state.Count - 1);
        return true;
    }
}
