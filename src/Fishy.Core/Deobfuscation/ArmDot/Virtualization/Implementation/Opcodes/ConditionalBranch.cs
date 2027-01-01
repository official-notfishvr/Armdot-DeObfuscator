using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitConditionalBranch(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (context.Vm.Operands.Length < 2 || !context.Labels.TryGetValue(context.Vm.Operands[0], out var trueTarget) || !context.Labels.TryGetValue(context.Vm.Operands[1], out var falseTarget) || context.Depth == 0)
        {
            reason = "conditional branch target or stack condition is invalid";
            return false;
        }
        var comparisonInstruction = context.Vm.Handler.Body.FirstOrDefault(item => item.OpCode.Code is Code.Cgt or Code.Cgt_Un or Code.Clt or Code.Clt_Un or Code.Ceq);
        if (comparisonInstruction is not null && context.Depth >= 1)
        {
            var hasTwoOperands = context.Depth >= 2 && !HasImplicitConditionalOperand(context.Vm.Handler.Body, comparisonInstruction);
            if (hasTwoOperands)
                context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 2, context.State[^2])));
            context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 1, context.State[^1])));
            if (!hasTwoOperands)
                context.Instructions.Add(context.State[^1] == StackKind.Object ? Instruction.Create(OpCodes.Ldnull) : Instruction.Create(OpCodes.Ldc_I4_0));
            var branch = comparisonInstruction.OpCode.Code switch
            {
                Code.Cgt => OpCodes.Bgt,
                Code.Cgt_Un => OpCodes.Bgt_Un,
                Code.Clt => OpCodes.Blt,
                Code.Clt_Un => OpCodes.Blt_Un,
                _ => OpCodes.Beq,
            };
            var comparisonIsInverted = IsConditionalResultInverted(context.Vm.Handler.Body, comparisonInstruction);
            context.Instructions.Add(Instruction.Create(branch, comparisonIsInverted ? falseTarget : trueTarget));
            context.Instructions.Add(Instruction.Create(OpCodes.Br, comparisonIsInverted ? trueTarget : falseTarget));
        }
        else
        {
            context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 1, context.State[^1])));
            context.Instructions.Add(Instruction.Create(OpCodes.Brtrue, trueTarget));
            context.Instructions.Add(Instruction.Create(OpCodes.Br, falseTarget));
        }
        return true;
    }

    private static bool HasImplicitConditionalOperand(IReadOnlyList<Instruction> body, Instruction comparison)
    {
        var comparisonIndex = -1;
        for (var index = 0; index < body.Count; index++)
            if (ReferenceEquals(body[index], comparison))
            {
                comparisonIndex = index;
                break;
            }
        if (comparisonIndex < 0)
            return false;
        var preceding = body.Take(comparisonIndex).LastOrDefault(instruction => instruction.OpCode.Code != Code.Nop);
        return preceding?.OpCode.Code == Code.Ldnull || preceding is not null && TryGetInt(preceding, out _);
    }

    private static bool IsConditionalResultInverted(IReadOnlyList<Instruction> body, Instruction comparison)
    {
        var comparisonIndex = -1;
        for (var index = 0; index < body.Count; index++)
            if (ReferenceEquals(body[index], comparison))
            {
                comparisonIndex = index;
                break;
            }
        if (comparisonIndex < 0)
            return false;
        var following = body.Skip(comparisonIndex + 1).Where(instruction => instruction.OpCode.Code != Code.Nop).Take(4).ToArray();
        return following.Length == 4 && TryGetInt(following[0], out var firstConstant) && firstConstant == -1 && following[1].OpCode.Code == Code.Add && TryGetInt(following[2], out var secondConstant) && secondConstant == -1 && following[3].OpCode.Code == Code.Mul;
    }

    private static bool ApplyConditionalBranch(MethodDef method, VmInstruction item, List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        var comparison = item.Handler.Body.FirstOrDefault(instruction => instruction.OpCode.Code is Code.Cgt or Code.Cgt_Un or Code.Clt or Code.Clt_Un or Code.Ceq);
        if (comparison is not null)
        {
            if (state.Count == 0)
            {
                reason = $"conditional comparison needs compatible values (stack: {string.Join(",", state)})";
                return false;
            }
            var consumedValues = TryGetStackPointerAdjustment(item.Handler.Body, out var pointerAdjustment) ? pointerAdjustment : Math.Min(HasImplicitConditionalOperand(item.Handler.Body, comparison) ? 1 : 2, state.Count);
            if (consumedValues < 0 || consumedValues > state.Count)
            {
                reason = $"conditional handler removes {consumedValues} values from a stack containing {state.Count}";
                return false;
            }
            if (consumedValues > 0)
                state.RemoveRange(state.Count - consumedValues, consumedValues);
            return true;
        }
        if (state.Count > 0 && state[^1] is StackKind.Int32 or StackKind.Object)
        {
            state.RemoveAt(state.Count - 1);
            return true;
        }
        reason = "conditional branch has no integer condition";
        return false;
    }
}
