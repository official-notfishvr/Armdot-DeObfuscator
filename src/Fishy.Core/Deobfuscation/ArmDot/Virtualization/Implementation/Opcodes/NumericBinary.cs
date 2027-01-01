using System;
using System.Collections.Generic;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitNumericBinary(VmEmissionContext context, OpCode opcode, out string reason)
    {
        var resultKind =
            opcode.Code is Code.Ceq or Code.Clt or Code.Clt_Un or Code.Cgt or Code.Cgt_Un ? StackKind.Int32
            : context.State.Count > 1 ? context.State[^2]
            : StackKind.Int32;
        return EmitNumericBinary(context, opcode, resultKind, out reason);
    }

    private static bool EmitNumericBinary(VmEmissionContext context, OpCode opcode, StackKind resultKind, out string reason)
    {
        reason = string.Empty;
        if (context.Depth < 2 || !AreCompatibleBinaryOperands(opcode, context.State[^2], context.State[^1]))
        {
            reason = $"{opcode.Name} needs two compatible numeric values";
            return false;
        }
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 2, context.State[^2])));
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 1, context.State[^1])));
        if (opcode.Code is Code.Add or Code.Sub && context.State[^2] == StackKind.ManagedPointer && context.State[^1] == StackKind.Int32)
            context.Instructions.Add(Instruction.Create(OpCodes.Conv_I));
        context.Instructions.Add(Instruction.Create(opcode));
        context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(context.Depth - 2, resultKind)));
        return true;
    }

    private static bool ApplyNumericBinary(List<StackKind> state, Operation operation, out string reason)
    {
        reason = string.Empty;
        if (state.Count < 2 || !AreCompatibleBinaryOperands(operation, state[^2], state[^1]))
        {
            reason = "binary operation needs two compatible numeric values";
            return false;
        }
        var resultKind = operation is Operation.Equal or Operation.LessThan or Operation.LessThanUnsigned or Operation.GreaterThan or Operation.GreaterThanUnsigned ? StackKind.Int32 : GetBinaryResultKind(operation, state[^2], state[^1]);
        state.RemoveRange(state.Count - 2, 2);
        state.Add(resultKind);
        return true;
    }

    private static StackKind GetBinaryResultKind(Operation operation, StackKind left, StackKind right) =>
        operation is Operation.Add or Operation.Subtract && left == StackKind.ManagedPointer && right == StackKind.Int32 ? StackKind.ManagedPointer
        : (operation is Operation.Add or Operation.CheckedAdd or Operation.CheckedAddUnsigned or Operation.Subtract or Operation.CheckedSubtract or Operation.CheckedSubtractUnsigned) && (left == StackKind.NativeInt || right == StackKind.NativeInt) ? StackKind.NativeInt
        : left;

    private static bool AreCompatibleBinaryOperands(OpCode opcode, StackKind left, StackKind right) =>
        AreCompatibleBinaryOperands(
            opcode.Code is Code.Ceq ? Operation.Equal
                : opcode.Code is Code.Clt ? Operation.LessThan
                : opcode.Code is Code.Clt_Un ? Operation.LessThanUnsigned
                : opcode.Code is Code.Cgt ? Operation.GreaterThan
                : opcode.Code is Code.Cgt_Un ? Operation.GreaterThanUnsigned
                : opcode.Code is Code.Add ? Operation.Add
                : opcode.Code is Code.Add_Ovf ? Operation.CheckedAdd
                : opcode.Code is Code.Add_Ovf_Un ? Operation.CheckedAddUnsigned
                : opcode.Code is Code.Sub ? Operation.Subtract
                : opcode.Code is Code.Sub_Ovf ? Operation.CheckedSubtract
                : opcode.Code is Code.Sub_Ovf_Un ? Operation.CheckedSubtractUnsigned
                : opcode.Code is Code.Mul ? Operation.Multiply
                : opcode.Code is Code.Mul_Ovf ? Operation.CheckedMultiply
                : opcode.Code is Code.Mul_Ovf_Un ? Operation.CheckedMultiplyUnsigned
                : opcode.Code is Code.Rem ? Operation.Remainder
                : opcode.Code is Code.Rem_Un ? Operation.RemainderUnsigned
                : opcode.Code is Code.Div_Un ? Operation.DivideUnsigned
                : opcode.Code is Code.And ? Operation.And
                : opcode.Code is Code.Or ? Operation.Or
                : opcode.Code is Code.Shl ? Operation.ShiftLeft
                : opcode.Code is Code.Shr ? Operation.ShiftRight
                : opcode.Code is Code.Shr_Un ? Operation.ShiftRightUnsigned
                : Operation.Divide,
            left,
            right
        );

    private static bool AreCompatibleBinaryOperands(Operation operation, StackKind left, StackKind right)
    {
        if (operation is Operation.Add or Operation.Subtract && left == StackKind.ManagedPointer && right == StackKind.Int32)
            return true;
        if (operation is Operation.ShiftLeft or Operation.ShiftRight or Operation.ShiftRightUnsigned)
            return left is StackKind.Int32 or StackKind.Int64 or StackKind.NativeInt && right is StackKind.Int32 or StackKind.NativeInt;
        if (left == right)
            return operation is Operation.Equal or Operation.LessThan or Operation.LessThanUnsigned or Operation.GreaterThan or Operation.GreaterThanUnsigned || left is StackKind.Int32 or StackKind.Int64 or StackKind.Float32 or StackKind.Float64 or StackKind.NativeInt;
        if (operation is Operation.Add or Operation.CheckedAdd or Operation.CheckedAddUnsigned or Operation.Subtract or Operation.CheckedSubtract or Operation.CheckedSubtractUnsigned)
            return (left is StackKind.NativeInt or StackKind.Int32) && (right is StackKind.NativeInt or StackKind.Int32);
        if (operation is Operation.And or Operation.Or or Operation.Xor)
            return (left is StackKind.Int32 or StackKind.Int64 or StackKind.NativeInt) && (right is StackKind.Int32 or StackKind.Int64 or StackKind.NativeInt);
        if (operation is Operation.Multiply or Operation.CheckedMultiply or Operation.CheckedMultiplyUnsigned or Operation.Divide or Operation.DivideUnsigned or Operation.Remainder or Operation.RemainderUnsigned)
            return (left is StackKind.Int32 or StackKind.Int64 or StackKind.Float32 or StackKind.Float64) && left == right;
        return false;
    }
}
