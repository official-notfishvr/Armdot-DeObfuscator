using dnlib.DotNet.Emit;

namespace Fishy.Infrastructure.Implementation;

internal sealed partial class ControlFlowGraph
{
    public static ControlFlowOpcodeInfo GetOpcodeInfo(Instruction instruction)
    {
        ArgumentNullException.ThrowIfNull(instruction);
        var code = instruction.OpCode.Code;
        return new ControlFlowOpcodeInfo(code, GetCanonicalCode(code), instruction.OpCode.OperandType, instruction.OpCode.FlowControl, instruction.OpCode.StackBehaviourPop, instruction.OpCode.StackBehaviourPush, IsPrefix(instruction), IsBlockTerminator(instruction));
    }

    public static Code GetCanonicalCode(Code code) =>
        code switch
        {
            Code.Ldc_I4_S or Code.Ldc_I4_M1 or Code.Ldc_I4_0 or Code.Ldc_I4_1 or Code.Ldc_I4_2 or Code.Ldc_I4_3 or Code.Ldc_I4_4 or Code.Ldc_I4_5 or Code.Ldc_I4_6 or Code.Ldc_I4_7 or Code.Ldc_I4_8 => Code.Ldc_I4,
            Code.Ldarg_S or Code.Ldarg_0 or Code.Ldarg_1 or Code.Ldarg_2 or Code.Ldarg_3 => Code.Ldarg,
            Code.Ldloc_S or Code.Ldloc_0 or Code.Ldloc_1 or Code.Ldloc_2 or Code.Ldloc_3 => Code.Ldloc,
            Code.Stloc_S or Code.Stloc_0 or Code.Stloc_1 or Code.Stloc_2 or Code.Stloc_3 => Code.Stloc,
            Code.Br_S => Code.Br,
            Code.Brtrue_S => Code.Brtrue,
            Code.Brfalse_S => Code.Brfalse,
            Code.Beq_S => Code.Beq,
            Code.Bne_Un_S => Code.Bne_Un,
            Code.Blt_S => Code.Blt,
            Code.Blt_Un_S => Code.Blt_Un,
            Code.Bge_S => Code.Bge,
            Code.Bge_Un_S => Code.Bge_Un,
            Code.Bgt_S => Code.Bgt,
            Code.Bgt_Un_S => Code.Bgt_Un,
            Code.Ble_S => Code.Ble,
            Code.Ble_Un_S => Code.Ble_Un,
            Code.Leave_S => Code.Leave,
            _ => code,
        };

    public static int GetOperandCount(Code code) =>
        code switch
        {
            Code.Br => 1,
            Code.Brtrue or Code.Brfalse or Code.Beq or Code.Bne_Un or Code.Blt or Code.Blt_Un or Code.Bge or Code.Bge_Un or Code.Bgt or Code.Bgt_Un or Code.Ble or Code.Ble_Un => 2,
            Code.Leave => 1,
            Code.Ldc_I4 or Code.Ldarg or Code.Ldloc or Code.Stloc or Code.Ldstr or Code.Ldnull or Code.Ldsfld or Code.Box or Code.Call or Code.Callvirt or Code.Newobj => 1,
            _ => 0,
        };

    public static int GetInstructionRecordLength(Code code, int operandSlotSize = 8)
    {
        if (operandSlotSize < 0)
            throw new ArgumentOutOfRangeException(nameof(operandSlotSize));
        return checked(1 + GetOperandCount(code) * operandSlotSize);
    }

    public static bool TryGetIntegerOperation(Code code, out OpCode operation)
    {
        operation = code switch
        {
            Code.Add => OpCodes.Add,
            Code.Sub => OpCodes.Sub,
            Code.Mul => OpCodes.Mul,
            Code.Div => OpCodes.Div,
            Code.Rem => OpCodes.Rem,
            Code.Ceq => OpCodes.Ceq,
            Code.Cgt_Un => OpCodes.Cgt_Un,
            Code.And => OpCodes.And,
            Code.Or => OpCodes.Or,
            Code.Xor => OpCodes.Xor,
            Code.Shl => OpCodes.Shl,
            Code.Shr => OpCodes.Shr,
            Code.Shr_Un => OpCodes.Shr_Un,
            Code.Neg => OpCodes.Neg,
            Code.Not => OpCodes.Not,
            Code.Clt => OpCodes.Clt,
            Code.Clt_Un => OpCodes.Clt_Un,
            _ => OpCodes.Nop,
        };
        return code is Code.Add or Code.Sub or Code.Mul or Code.Div or Code.Rem or Code.Ceq or Code.Cgt_Un or Code.And or Code.Or or Code.Xor or Code.Shl or Code.Shr or Code.Shr_Un or Code.Neg or Code.Not or Code.Clt or Code.Clt_Un;
    }
}

internal readonly record struct ControlFlowOpcodeInfo(Code Code, Code CanonicalCode, OperandType OperandType, FlowControl FlowControl, StackBehaviour StackPop, StackBehaviour StackPush, bool IsPrefix, bool IsTerminator);
