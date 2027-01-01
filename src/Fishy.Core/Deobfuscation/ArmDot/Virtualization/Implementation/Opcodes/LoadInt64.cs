using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitLoadInt64(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        var operands = context.Vm.Operands;
        if (operands.Length is < 1 or > 2)
        {
            reason = "64-bit constant has an unsupported encoded width";
            return false;
        }
        if (operands.Length == 1)
        {
            var argumentIndex = operands[0];
            if (argumentIndex >= 0 && argumentIndex < context.Int64Locals.Length)
            {
                context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.Int64Locals[argumentIndex]));
                context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(context.Depth, StackKind.Int64)));
                return true;
            }
        }
        var value = operands.Length == 1 ? operands[0] : unchecked((long)(uint)operands[0] | ((long)(uint)operands[1] << 32));
        context.Instructions.Add(Instruction.Create(OpCodes.Ldc_I8, value));
        context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(context.Depth, StackKind.Int64)));
        return true;
    }

    private static bool ApplyLoadInt64(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        state.Add(StackKind.Int64);
        return true;
    }

    private static bool EmitStoreInt64(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (context.Vm.Operands.Length != 1 || context.Vm.Operands[0] < 0 || context.Vm.Operands[0] >= context.Int64Locals.Length || context.Depth == 0 || context.State[^1] != StackKind.Int64)
        {
            reason = "64-bit local store has an invalid slot or no 64-bit value";
            return false;
        }
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 1, StackKind.Int64)));
        context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.Int64Locals[context.Vm.Operands[0]]));
        return true;
    }

    private static bool ApplyStoreInt64(VmInstruction item, List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (item.Operands.Length != 1 || item.Operands[0] < 0 || state.Count == 0 || state[^1] != StackKind.Int64)
        {
            reason = "64-bit local store has an invalid slot or no 64-bit value";
            return false;
        }
        state.RemoveAt(state.Count - 1);
        return true;
    }

    private static Local[] CreateVirtualInt64Locals(MethodDef method, IReadOnlyList<VmInstruction> decoded, CilBody output)
    {
        var indices = decoded.Where(item => (item.Operation is Operation.LoadInt64 or Operation.StoreInt64) && item.Operands.Length == 1).Select(item => item.Operands[0]).Where(index => index >= 0).ToArray();
        if (indices.Length == 0)
            return [];
        var locals = new Local[indices.Max() + 1];
        for (var index = 0; index < locals.Length; index++)
        {
            locals[index] = new Local(method.Module.CorLibTypes.Int64);
            output.Variables.Add(locals[index]);
        }
        return locals;
    }
}
