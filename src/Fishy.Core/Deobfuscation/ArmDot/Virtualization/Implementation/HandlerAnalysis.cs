using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static string _lastUnboxFailure = string.Empty;

    private static bool TryFindOpcodeLocal(CilBody body, out Local opcodeLocal, out Instruction loopHeader)
    {
        opcodeLocal = null!;
        loopHeader = null!;
        var instructionIndexes = body.Instructions.Select((instruction, index) => (instruction, index)).ToDictionary(pair => pair.instruction, pair => pair.index);
        foreach (var instruction in body.Instructions)
        {
            if (instruction.OpCode.Code is not (Code.Br or Code.Br_S) || instruction.Operand is not Instruction target)
                continue;
            if (!instructionIndexes.TryGetValue(target, out var targetIndex) || targetIndex + 4 >= body.Instructions.Count)
                continue;
            for (var index = targetIndex; index + 2 < body.Instructions.Count && index < targetIndex + 32; index++)
            {
                if (!TryGetLoadedLocal(body.Instructions[index], body, out _))
                    continue;
                if (body.Instructions[index + 1].OpCode.Code != Code.Ldind_I1 || !TryGetStoredLocal(body.Instructions[index + 2], body, out var code))
                    continue;
                opcodeLocal = code;
                loopHeader = target;
                return true;
            }
        }
        return false;
    }

    private static bool TryReadHandlers(MethodDef method, Local opcodeLocal, Instruction loopHeader, out Dictionary<byte, Handler> handlers, out Local streamCursor, out string reason)
    {
        handlers = [];
        streamCursor = null!;
        reason = string.Empty;
        var instructions = method.Body!.Instructions;
        var instructionIndexes = instructions.Select((instruction, index) => (instruction, index)).ToDictionary(pair => pair.instruction, pair => pair.index);
        if (!instructionIndexes.TryGetValue(loopHeader, out var loopIndex))
        {
            reason = "opcode dispatch loop header is missing";
            return false;
        }

        Local? detectedStreamCursor = null;
        for (var cursor = loopIndex; cursor + 2 < instructions.Count && cursor < loopIndex + 24; cursor++)
        {
            if (
                instructions[cursor].OpCode.Code is (Code.Ldloc or Code.Ldloc_S)
                && instructions[cursor + 1].OpCode.Code == Code.Ldind_I1
                && TryGetStoredLocal(instructions[cursor + 2], method.Body, out var codeLocal)
                && ReferenceEquals(codeLocal, opcodeLocal)
                && instructions[cursor].Operand is Local pointer
            )
            {
                detectedStreamCursor = pointer;
                break;
            }
        }
        var offsetUses = new Dictionary<Local, int>();
        for (var cursor = 0; cursor + 3 < instructions.Count; cursor++)
        {
            if (
                instructions[cursor].OpCode.Code is not (Code.Ldloc or Code.Ldloc_S)
                || instructions[cursor + 1].OpCode.Code is not (Code.Ldloc or Code.Ldloc_S)
                || instructions[cursor + 2].OpCode.Code != Code.Add
                || instructions[cursor + 3].OpCode.Code is not (Code.Ldind_I1 or Code.Ldind_U1 or Code.Ldind_I4 or Code.Ldind_I8)
                || instructions[cursor + 1].Operand is not Local candidate
            )
                continue;
            offsetUses[candidate] = offsetUses.GetValueOrDefault(candidate) + 1;
        }
        var rankedOffsets = offsetUses.Select(pair => (Local: pair.Key, Uses: pair.Value, Advances: CountCursorAdvances(instructions, pair.Key))).Where(candidate => candidate.Advances > 0).OrderByDescending(candidate => candidate.Advances).ThenByDescending(candidate => candidate.Uses).ToArray();
        if (rankedOffsets.Length > 0)
            detectedStreamCursor = rankedOffsets[0].Local;
        var cursorPair = FindBytecodeCursorPair(instructions);
        if (detectedStreamCursor is null)
        {
            reason = "bytecode cursor local was not recognized";
            return false;
        }
        streamCursor = detectedStreamCursor;

        var unsupportedHandlers = new List<string>();
        for (var index = loopIndex; index + 4 < instructions.Count; index++)
        {
            if (
                !TryGetInt(instructions[index], out var opcode)
                || opcode is < 0 or > byte.MaxValue
                || !TryGetLoadedLocal(instructions[index + 1], method.Body, out var comparedLocal)
                || !ReferenceEquals(comparedLocal, opcodeLocal)
                || instructions[index + 2].OpCode.Code is not (Code.Bgt or Code.Bgt_S or Code.Bgt_Un or Code.Bgt_Un_S)
                || instructions[index + 3].OpCode.Code is not (Code.Br or Code.Br_S)
                || instructions[index + 3].Operand is not Instruction handlerStart
            )
                continue;

            if (!instructionIndexes.TryGetValue(handlerStart, out var startIndex) || startIndex <= loopIndex || handlers.ContainsKey((byte)opcode))
                continue;
            var handlerEnd = instructions.Count;
            for (var cursor = startIndex; cursor < instructions.Count; cursor++)
            {
                if (instructions[cursor].OpCode.Code is Code.Br or Code.Br_S && ReferenceEquals(instructions[cursor].Operand, loopHeader))
                {
                    handlerEnd = cursor + 1;
                    break;
                }
            }
            if (handlerEnd <= startIndex)
                continue;

            var body = instructions.Skip(startIndex).Take(handlerEnd - startIndex).ToArray();
            if (!TryClassify(body, method, loopHeader, streamCursor, out var operation))
            {
                unsupportedHandlers.Add($"{opcode}@IL_{instructions[startIndex].Offset:X4}[{string.Join('/', body.Select(item => item.OpCode.Code).Distinct())}]");
                continue;
            }
            if (operation == Operation.LoadInt64 && CountCursorAdvances(body, streamCursor) == 0)
                operation = Operation.Duplicate;
            var operandCount = CountOperands(body, operation, streamCursor, cursorPair);
            if (operation == Operation.ConvertInt64 && operandCount == 1 && TryGetStackPointerDelta(method, body, out var int64StackDelta) && int64StackDelta < 0)
                operation = Operation.StoreInt64;
            if (operation == Operation.LoadObject && operandCount == 0 && TryGetStackPointerDelta(method, body, out var objectStackDelta) && objectStackDelta > 0)
                operation = Operation.Duplicate;
            var handlerOperandCount = CountOperands(body, operation, streamCursor, cursorPair);
            var hasStackDelta = TryGetStackPointerDelta(method, body, out var stackDelta);
            handlers[(byte)opcode] = new Handler((byte)opcode, operation, body, handlerOperandCount, hasStackDelta ? stackDelta : null);
        }
        if (!handlers.ContainsKey(0) && TryFindDefaultBranchHandler(method, opcodeLocal, loopHeader, streamCursor, cursorPair, out var zeroHandler))
            handlers.Add(0, zeroHandler);
        if (unsupportedHandlers.Count > 0)
        {
            reason = "unsupported opcode handlers: " + string.Join(", ", unsupportedHandlers);
            return false;
        }
        if (handlers.Count == 0)
            reason = "no opcode handlers were recognized";
        return handlers.Count > 0;
    }

    private static bool TryFindDefaultBranchHandler(MethodDef method, Local opcodeLocal, Instruction loopHeader, Local streamCursor, (Local Base, Local Offset)? cursorPair, out Handler handler)
    {
        handler = null!;
        var instructions = method.Body!.Instructions;
        var loopIndex = instructions.IndexOf(loopHeader);
        for (var index = loopIndex; index + 2 < instructions.Count; index++)
        {
            if (!TryGetInt(instructions[index], out var constant) || constant != 1)
                continue;
            var nextIsOpcode = TryGetLoadedLocal(instructions[index + 1], method.Body, out var local) && ReferenceEquals(local, opcodeLocal);
            var previousIsOpcode = index > loopIndex && TryGetLoadedLocal(instructions[index - 1], method.Body, out local) && ReferenceEquals(local, opcodeLocal);
            var branchIndex =
                nextIsOpcode ? index + 2
                : previousIsOpcode ? index + 1
                : -1;
            if (branchIndex < 0 || instructions[branchIndex].OpCode.Code is not (Code.Blt or Code.Blt_S or Code.Blt_Un or Code.Blt_Un_S) || instructions[branchIndex].Operand is not Instruction defaultStart)
                continue;

            var startIndex = instructions.IndexOf(defaultStart);
            if (startIndex <= loopIndex)
                continue;
            var endIndex = instructions.Count;
            for (var cursor = startIndex; cursor < instructions.Count; cursor++)
                if (instructions[cursor].OpCode.Code is Code.Br or Code.Br_S && ReferenceEquals(instructions[cursor].Operand, loopHeader))
                {
                    endIndex = cursor + 1;
                    break;
                }
            var body = instructions.Skip(startIndex).Take(endIndex - startIndex).ToArray();
            if (!TryClassify(body, method, loopHeader, streamCursor, out var operation))
                operation = Operation.Unsupported;
            if ((operation is Operation.Nop or Operation.Unsupported) && HasSharedBranchDispatch(body, method, loopHeader))
                operation = Operation.Branch;
            else if ((operation is Operation.Nop or Operation.Unsupported) && HasBytecodeCursorRead(body, cursorPair))
                operation = Operation.Nop;
            if (operation is not (Operation.Branch or Operation.Nop))
                continue;
            var hasStackDelta = TryGetStackPointerDelta(method, body, out var stackDelta);
            var operandCount = operation == Operation.Branch ? 1 : CountEncodedOperandCount(body, streamCursor, cursorPair);
            handler = new Handler(0, operation, body, operandCount, hasStackDelta ? stackDelta : null);
            return true;
        }
        return false;
    }

    private static bool TryClassify(Instruction[] body, MethodDef method, Instruction loopHeader, Local streamCursor, out Operation operation)
    {
        operation = Operation.Unsupported;
        var codes = body.Select(instruction => instruction.OpCode.Code).ToHashSet();
        var calls = body.Where(instruction => instruction.OpCode.Code is Code.Call or Code.Callvirt or Code.Newobj).ToArray();
        if (
            TryFindTerminationFlag(method.Body!, loopHeader, out var terminationFlag)
            && body.Any(instruction => TryGetInt(instruction, out var value) && value == 1)
            && body.Any(instruction => TryGetStoredLocal(instruction, method.Body!, out var storedLocal) && ReferenceEquals(storedLocal, terminationFlag))
        )
            operation = Operation.Return;
        else if (codes.Contains(Code.Cgt_Un) && codes.Contains(Code.Mul) && HasEvaluationStackArrayAccess(body) && StackValueReadCount(body) > 1 && HasCursorValueRead(body, streamCursor))
            operation = Operation.Switch;
        else if ((codes.Contains(Code.Cgt) || codes.Contains(Code.Cgt_Un) || codes.Contains(Code.Clt) || codes.Contains(Code.Clt_Un) || codes.Contains(Code.Ceq)) && HasEvaluationStackArrayAccess(body) && codes.Contains(Code.Stloc) && codes.Contains(Code.Add))
            operation = Operation.ConditionalBranch;
        else if (codes.Contains(Code.Ceq) && codes.Contains(Code.Mul) && codes.Contains(Code.Stloc) && !codes.Contains(Code.Stind_I4))
            operation = StackValueReadCount(body) > 1 ? Operation.EqualBranch : Operation.ConditionalBranch;
        else if (body.Length > 0 && body[^1].OpCode.Code == Code.Ret)
            operation = Operation.Return;
        else if (calls.Any(instruction => instruction.Operand is IMethod target && (target.ResolveMethodDef() is { } definition && TryGetSingleAddressTarget(definition, out _) || TryGetDirectAddressTarget(target, out _))))
            operation = Operation.LoadStaticFieldAddress;
        else if (TryGetVmUnboxProperty(body, out _, out _))
            operation = Operation.LoadUnboxedProperty;
        else if (codes.Contains(Code.Calli))
            operation = Operation.Call;
        else if (calls.Any(instruction => instruction.Operand is IMethod target && target.ResolveMethodDef() is { } definition && IsIndexDispatcher(definition)))
            operation = Operation.Call;
        else if (codes.Contains(Code.Throw) && codes.Contains(Code.Castclass))
            operation = Operation.Throw;
        else if (codes.Contains(Code.Stelem_I1) && codes.Contains(Code.Ldelem_Ref) && FirstElementAddress(body) == "System.Int64" && body.Any(instruction => instruction.OpCode.Code == Code.Castclass && instruction.Operand is ITypeDefOrRef castType && castType.FullName == "System.Byte[]"))
            operation = Operation.StoreElementI1;
        else if (codes.Contains(Code.Stelem_I2) && codes.Contains(Code.Ldelem_Ref) && FirstElementAddress(body) == "System.Int64")
            operation = Operation.StoreElementI2;
        else if (FirstElementAddress(body) == "System.Int64" && codes.Contains(Code.Stind_I4) && body.Any(instruction => instruction.OpCode.Code == Code.Ldelema && instruction.Operand is ITypeDefOrRef type && type.FullName == "System.SByte"))
            operation = Operation.LoadSByte;
        else if (codes.Contains(Code.Ldind_U1) && codes.Contains(Code.Stind_I4) && FirstElementAddress(body) == "System.Int64")
            operation = Operation.LoadIndirectU1;
        else if (
            codes.Contains(Code.Ldind_R8)
            && codes.Contains(Code.Stind_R8)
            && HasEvaluationStackArrayAccess(body)
            && body.Any(instruction => instruction.OpCode.Code == Code.Ldelema && instruction.Operand is ITypeDefOrRef type && type.FullName == "System.Double")
            && TryGetStackPointerDelta(method, body, out var doubleStoreDelta)
            && doubleStoreDelta < 0
        )
            operation = Operation.StoreDouble;
        else if (
            codes.Contains(Code.Ldind_R8)
            && codes.Contains(Code.Stind_R8)
            && HasEvaluationStackArrayAccess(body)
            && body.Any(instruction => instruction.OpCode.Code == Code.Ldelema && instruction.Operand is ITypeDefOrRef type && type.FullName == "System.Double")
            && TryGetStackPointerDelta(method, body, out var doubleLoadDelta)
            && doubleLoadDelta > 0
        )
            operation = Operation.LoadDouble;
        else if (codes.Contains(Code.Ldind_R8) && codes.Contains(Code.Stind_R8) && HasEvaluationStackArrayAccess(body) && CountCursorAdvances(body, streamCursor) >= 2 && TryGetStackPointerDelta(method, body, out var floatConstantDelta) && floatConstantDelta > 0)
            operation = Operation.LoadFloat64;
        else if (codes.Contains(Code.Ldind_R8) && codes.Contains(Code.Stind_R8) && codes.Contains(Code.Add) && HasEvaluationStackArrayAccess(body) && TryGetStackPointerDelta(method, body, out var floatAddDelta) && floatAddDelta < 0)
            operation = Operation.Add;
        else if (codes.Contains(Code.Ldind_R8) && codes.Contains(Code.Stind_R8) && HasEvaluationStackArrayAccess(body) && TryGetStackPointerAdjustment(body, out var floatStackAdjustment) && floatStackAdjustment > 0)
            operation = Operation.Duplicate;
        else if (codes.Contains(Code.Ldind_R8) && codes.Contains(Code.Stind_R8) && HasEvaluationStackArrayAccess(body) && TryGetStackPointerAdjustment(body, out floatStackAdjustment) && floatStackAdjustment < 0)
            operation = Operation.Nop;
        else if (HasEvaluationStackArrayAccess(body) && codes.Contains(Code.And))
            operation = Operation.And;
        else if (HasEvaluationStackArrayAccess(body) && codes.Contains(Code.Or))
            operation = Operation.Or;
        else if (HasEvaluationStackArrayAccess(body) && codes.Contains(Code.Shl))
            operation = Operation.ShiftLeft;
        else if (HasEvaluationStackArrayAccess(body) && codes.Contains(Code.Shr_Un))
            operation = Operation.ShiftRightUnsigned;
        else if (HasEvaluationStackArrayAccess(body) && codes.Contains(Code.Shr))
            operation = Operation.ShiftRight;
        else if (codes.Contains(Code.Xor) && calls.Any(instruction => instruction.Operand is IMethod target && target.DeclaringType?.FullName == "System.String"))
            operation = Operation.LoadString;
        else if (codes.Contains(Code.Stfld))
            operation = Operation.StoreField;
        else if (codes.Contains(Code.Stsfld))
            operation = Operation.StoreStaticField;
        else if (codes.Contains(Code.Ldftn))
            operation = Operation.LoadFunctionPointer;
        else if (codes.Contains(Code.Newarr))
            operation = Operation.NewArray;
        else if (codes.Contains(Code.Ldlen) && HasEvaluationStackArrayAccess(body) && (codes.Contains(Code.Stind_I) || codes.Contains(Code.Stind_I4) || codes.Contains(Code.Stelem_I1)))
            operation = Operation.ArrayLength;
        else if (codes.Contains(Code.Ldelem_R8) && codes.Contains(Code.Stind_R8) && codes.Contains(Code.Stelem_I1))
            operation = Operation.LoadElementR8;
        else if (codes.Contains(Code.Ldelem_I4) && codes.Contains(Code.Stind_I4) && codes.Contains(Code.Stelem_I1) && body.Any(instruction => instruction.OpCode.Code == Code.Castclass && instruction.Operand is ITypeDefOrRef castType && castType.FullName == "System.Int32[]"))
            operation = Operation.LoadElementI4;
        else if (codes.Contains(Code.Stelem_I4) && codes.Contains(Code.Ldind_I4) && codes.Contains(Code.Ldelema) && codes.Contains(Code.Ldelem_Ref))
            operation = Operation.StoreElementI4;
        else if (HasTypedArrayElementAccess(body, load: true))
            operation = Operation.LoadArrayElement;
        else if (HasTypedArrayElementAccess(body, load: false))
            operation = Operation.StoreArrayElement;
        else if (codes.Contains(Code.Clt) && HasEvaluationStackArrayAccess(body) && codes.Contains(Code.Stind_I4))
            operation = Operation.LessThan;
        else if (codes.Contains(Code.Clt_Un) && HasEvaluationStackArrayAccess(body) && codes.Contains(Code.Stind_I4))
            operation = Operation.LessThanUnsigned;
        else if (codes.Contains(Code.Cgt) && HasEvaluationStackArrayAccess(body) && codes.Contains(Code.Stind_I4))
            operation = Operation.GreaterThan;
        else if (codes.Contains(Code.Cgt_Un) && HasEvaluationStackArrayAccess(body) && codes.Contains(Code.Stind_I4))
            operation = Operation.GreaterThanUnsigned;
        else if (codes.Contains(Code.Ceq) && HasEvaluationStackArrayAccess(body) && codes.Contains(Code.Stind_I4))
            operation = Operation.Equal;
        else if (codes.Contains(Code.Neg) && codes.Contains(Code.Stind_I4) && HasEvaluationStackArrayAccess(body))
            operation = Operation.Negate;
        else if (codes.Contains(Code.Not) && codes.Contains(Code.Stind_I4) && HasEvaluationStackArrayAccess(body))
            operation = Operation.BitwiseNot;
        else if ((codes.Contains(Code.Conv_I4) || codes.Contains(Code.Conv_Ovf_I4) || codes.Contains(Code.Conv_Ovf_I4_Un)) && codes.Contains(Code.Stind_I4) && HasEvaluationStackArrayAccess(body))
            operation = Operation.ConvertInt32;
        else if (codes.Contains(Code.Ldsfld) && HasEvaluationStackArrayAccess(body) && codes.Contains(Code.Stind_I4))
            operation = Operation.LoadStaticField;
        else if (codes.Contains(Code.Ldfld) && HasEvaluationStackArrayAccess(body) && codes.Contains(Code.Stind_I4))
            operation = Operation.LoadField;
        else if (codes.Contains(Code.Box) && codes.Contains(Code.Stelem_Ref))
            operation = codes.Contains(Code.Ldtoken) ? Operation.LoadToken : Operation.Box;
        else if (codes.Contains(Code.Ldelem_Ref) && codes.Contains(Code.Stelem_Ref))
        {
            var arrayCast = body.Any(instruction => instruction.OpCode.Code == Code.Castclass && instruction.Operand is ITypeDefOrRef castType && castType.FullName.EndsWith("[]", StringComparison.Ordinal));
            operation =
                arrayCast && TryGetStackPointerAdjustment(body, out var adjustment)
                    ? adjustment == 1
                        ? Operation.LoadElementRef
                        : Operation.StoreElementRef
                    : ClassifyObjectTransfer(body, method);
        }
        else if (FirstElementAddress(body) == "System.SByte" && codes.Contains(Code.Stind_I1))
            operation = Operation.StoreSByte;
        else if (FirstElementAddress(body) is "System.Int16" or "System.Int32" && (codes.Contains(Code.Stind_I2) || codes.Contains(Code.Stind_I4)) && codes.Contains(Code.Ldelema))
            operation = Operation.StoreInt;
        else if (FirstElementAddress(body) == "System.Int64" && codes.Contains(Code.Stind_I4) && body.Any(instruction => instruction.OpCode.Code == Code.Ldelema && instruction.Operand is ITypeDefOrRef type && type.FullName == "System.Int32"))
            operation = Operation.LoadInt;
        else if (codes.Contains(Code.Stind_I4) && codes.Contains(Code.Ldind_U2) && body.Any(instruction => instruction.OpCode.Code == Code.Ldelema && instruction.Operand is ITypeDefOrRef type && type.FullName == "System.Int16"))
            operation = Operation.LoadInt;
        else if (FirstElementAddress(body) == "System.Int64" && codes.Contains(Code.Stind_I4) && HasCodePointerRead(body) && StackValueReadCount(body) == 0)
            operation = Operation.LoadConstant;
        else if (codes.Contains(Code.Add_Ovf_Un) && HasEvaluationStackArrayAccess(body))
            operation = Operation.CheckedAddUnsigned;
        else if (codes.Contains(Code.Add_Ovf) && HasEvaluationStackArrayAccess(body))
            operation = Operation.CheckedAdd;
        else if (codes.Contains(Code.Mul_Ovf_Un) && HasEvaluationStackArrayAccess(body))
            operation = Operation.CheckedMultiplyUnsigned;
        else if (codes.Contains(Code.Mul_Ovf) && HasEvaluationStackArrayAccess(body))
            operation = Operation.CheckedMultiply;
        else if (codes.Contains(Code.Sub_Ovf_Un) && HasEvaluationStackArrayAccess(body))
            operation = Operation.CheckedSubtractUnsigned;
        else if (codes.Contains(Code.Sub_Ovf) && HasEvaluationStackArrayAccess(body))
            operation = Operation.CheckedSubtract;
        else if (codes.Contains(Code.Mul) && HasEvaluationStackArrayAccess(body))
            operation = Operation.Multiply;
        else if (codes.Contains(Code.Div_Un) && HasEvaluationStackArrayAccess(body))
            operation = Operation.DivideUnsigned;
        else if (codes.Contains(Code.Div) && HasEvaluationStackArrayAccess(body))
            operation = Operation.Divide;
        else if (codes.Contains(Code.Rem_Un) && HasEvaluationStackArrayAccess(body))
            operation = Operation.RemainderUnsigned;
        else if (codes.Contains(Code.Rem) && HasEvaluationStackArrayAccess(body))
            operation = Operation.Remainder;
        else if (codes.Contains(Code.Add) && HasEvaluationStackArrayAccess(body) && (codes.Contains(Code.Stind_R8) || StackValueReadCount(body) > 1))
            operation = Operation.Add;
        else if (codes.Contains(Code.Add) && codes.Contains(Code.Stind_R8) && codes.Contains(Code.Ldind_R8) && HasEvaluationStackArrayAccess(body))
            operation = Operation.Add;
        else if (codes.Contains(Code.Xor) && HasEvaluationStackArrayAccess(body))
            operation = Operation.Xor;
        else if (codes.Contains(Code.Sub) && HasEvaluationStackArrayAccess(body) && StackValueReadCount(body) > 1 && codes.Contains(Code.Stind_I4))
            operation = Operation.Subtract;
        else if (codes.Contains(Code.Ldind_I8) && codes.Contains(Code.Stind_I8) && codes.Contains(Code.Stelem_I1) && HasEvaluationStackArrayAccess(body))
            operation = Operation.LoadInt64;
        else if ((codes.Contains(Code.Ldind_I8) || codes.Contains(Code.Conv_I8) || codes.Contains(Code.Conv_Ovf_I8) || codes.Contains(Code.Conv_Ovf_I8_Un)) && HasEvaluationStackArrayAccess(body) && codes.Contains(Code.Stind_I8))
            operation = Operation.ConvertInt64;
        else if (codes.Contains(Code.Stelem_I4) && HasCodePointerRead(body) && TryGetStackPointerDelta(method, body, out var stackDelta) && stackDelta > 0)
            operation = Operation.LoadConstant;
        else if (body.Length >= 4 && body[0].OpCode.Code is Code.Ldloc or Code.Ldloc_S && body[1].OpCode.Code is Code.Ldloc or Code.Ldloc_S && body[2].OpCode.Code == Code.Ldnull && body[3].OpCode.Code == Code.Stelem_Ref && codes.Contains(Code.Stelem_I1))
            operation = Operation.LoadNull;
        else if (codes.Contains(Code.Stloc) && codes.Contains(Code.Sub) && !codes.Contains(Code.Ldelema) && !codes.Contains(Code.Ldind_I4))
            operation = Operation.Pop;
        else if ((HasBytecodeCursorRead(body, FindBytecodeCursorPair(method.Body!.Instructions)) && codes.Contains(Code.Stloc) && codes.Contains(Code.Add)) || HasSharedBranchDispatch(body, method, loopHeader))
            operation = Operation.Branch;
        else if (codes.Count <= 4 && codes.All(code => code is Code.Nop or Code.Br or Code.Br_S))
            operation = Operation.Nop;
        else if (!codes.Any(code => code is Code.Ldelema or Code.Ldelem_Ref or Code.Stelem_Ref or Code.Call or Code.Callvirt or Code.Newobj or Code.Stfld or Code.Stsfld or Code.Throw or Code.Ret) && codes.Contains(Code.Add) && codes.Contains(Code.Stloc))
            operation = Operation.Nop;

        return operation != Operation.Unsupported;
    }

    private static bool HasTypedArrayElementAccess(IReadOnlyList<Instruction> body, bool load)
    {
        var arrayTypes = body.Where(instruction => instruction.OpCode.Code is Code.Castclass or Code.Isinst).Select(instruction => instruction.Operand as ITypeDefOrRef).OfType<ITypeDefOrRef>().Where(type => type.FullName.EndsWith("[]", StringComparison.Ordinal)).ToArray();
        if (arrayTypes.Length == 0)
            return false;

        foreach (
            var access in body.Where(instruction =>
                load
                    ? instruction.OpCode.Code is Code.Ldelem_I1 or Code.Ldelem_U1 or Code.Ldelem_I2 or Code.Ldelem_U2 or Code.Ldelem_I4 or Code.Ldelem_U4 or Code.Ldelem_I8 or Code.Ldelem_I or Code.Ldelem_R4 or Code.Ldelem_R8 or Code.Ldelem_Ref or Code.Ldelem
                    : instruction.OpCode.Code is Code.Stelem_I1 or Code.Stelem_I2 or Code.Stelem_I4 or Code.Stelem_I8 or Code.Stelem_I or Code.Stelem_R4 or Code.Stelem_R8 or Code.Stelem_Ref or Code.Stelem
            )
        )
        {
            if (arrayTypes.Any(arrayType => ArrayCastMatchesElement(access, arrayType)))
                return true;
        }
        return false;
    }

    private static bool ArrayCastMatchesElement(Instruction access, ITypeDefOrRef arrayType)
    {
        var element = arrayType.FullName[..^2];
        if (access.OpCode.Code is Code.Ldelem or Code.Stelem)
            return access.Operand is ITypeDefOrRef operandType && operandType.FullName == element;
        return access.OpCode.Code switch
        {
            Code.Ldelem_I1 or Code.Ldelem_U1 or Code.Stelem_I1 => element is "System.Boolean" or "System.Byte" or "System.SByte",
            Code.Ldelem_I2 or Code.Ldelem_U2 or Code.Stelem_I2 => element is "System.Int16" or "System.UInt16" or "System.Char",
            Code.Ldelem_I4 or Code.Ldelem_U4 or Code.Stelem_I4 => element is "System.Int32" or "System.UInt32",
            Code.Ldelem_I8 or Code.Stelem_I8 => element is "System.Int64" or "System.UInt64",
            Code.Ldelem_I or Code.Stelem_I => element is "System.IntPtr" or "System.UIntPtr",
            Code.Ldelem_R4 or Code.Stelem_R4 => element == "System.Single",
            Code.Ldelem_R8 or Code.Stelem_R8 => element == "System.Double",
            Code.Ldelem_Ref or Code.Stelem_Ref => element
                is not ("System.Boolean" or "System.Byte" or "System.SByte" or "System.Int16" or "System.UInt16" or "System.Char" or "System.Int32" or "System.UInt32" or "System.Int64" or "System.UInt64" or "System.IntPtr" or "System.UIntPtr" or "System.Single" or "System.Double"),
            _ => false,
        };
    }

    private static bool HasCursorValueRead(IEnumerable<Instruction> body, Local cursor)
    {
        var instructions = body.ToArray();
        for (var index = 0; index + 3 < instructions.Length; index++)
            if (
                instructions[index].OpCode.Code is Code.Ldloc or Code.Ldloc_S
                && ReferenceEquals(instructions[index].Operand, cursor)
                && instructions[index + 1].OpCode.Code is Code.Ldloc or Code.Ldloc_S
                && instructions[index + 2].OpCode.Code == Code.Add
                && instructions[index + 3].OpCode.Code == Code.Ldind_I4
            )
                return true;
        return false;
    }

    private static bool TryFindTerminationFlag(CilBody body, Instruction loopHeader, out Local flag)
    {
        flag = null!;
        var start = body.Instructions.IndexOf(loopHeader);
        if (start < 0)
            return false;
        for (var index = start; index + 4 < body.Instructions.Count && index < start + 10; index++)
        {
            if (
                !TryGetLoadedLocal(body.Instructions[index], body, out var candidate)
                || !TryGetInt(body.Instructions[index + 1], out var expected)
                || expected != 1
                || body.Instructions[index + 2].OpCode.Code is not (Code.Bne_Un or Code.Bne_Un_S)
                || body.Instructions[index + 3].OpCode.Code is not (Code.Br or Code.Br_S or Code.Leave or Code.Leave_S)
            )
                continue;
            var exit = body.Instructions[index + 3].Operand as Instruction;
            if (exit is null || body.Instructions.IndexOf(exit) <= start)
                continue;
            flag = candidate;
            return true;
        }
        return false;
    }

    private static bool TryGetSingleAddressTarget(MethodDef dispatcher, out IField field)
    {
        field = null!;
        if (!dispatcher.IsStatic || !dispatcher.HasBody)
            return false;
        var instructions = dispatcher.Body!.Instructions;
        var switchIndex = -1;
        for (var index = 0; index < instructions.Count; index++)
            if (instructions[index].OpCode.Code == Code.Switch && instructions[index].Operand is Instruction[])
            {
                switchIndex = index;
                break;
            }
        if (switchIndex < 0 || instructions[switchIndex].Operand is not Instruction[] targets)
            return false;

        var found = new List<IField>();
        for (var caseIndex = 0; caseIndex < targets.Length; caseIndex++)
        {
            var start = instructions.IndexOf(targets[caseIndex]);
            if (start < 0)
                continue;
            var nextStart = targets.Select(instructions.IndexOf).Where(index => index > start).DefaultIfEmpty(instructions.Count).Min();
            var targetMethod = instructions.Skip(start).Take(nextStart - start).Where(instruction => instruction.OpCode.Code is Code.Call or Code.Callvirt).Select(instruction => (instruction.Operand as IMethod)?.ResolveMethodDef()).FirstOrDefault(method => method is not null);
            if (targetMethod?.HasBody != true)
                continue;
            var addressField = targetMethod.Body!.Instructions.Where(instruction => instruction.OpCode.Code == Code.Ldsflda).Select(instruction => instruction.Operand as IField).FirstOrDefault(candidate => candidate is not null);
            if (addressField is not null && targetMethod.Body.Instructions.Any(instruction => instruction.OpCode.Code == Code.Ret))
                found.Add(addressField);
        }
        if (found.Count != 1)
            return false;
        field = found[0];
        return true;
    }

    private static bool TryGetVmUnboxProperty(Instruction[] body, out ITypeDefOrRef valueType, out IMethod getter)
    {
        _lastUnboxFailure = string.Empty;
        valueType = null!;
        getter = null!;
        var dispatchers = body.Where(instruction => instruction.OpCode.Code is Code.Call or Code.Callvirt).Select(instruction => (instruction.Operand as IMethod)?.ResolveMethodDef()).Where(method => method is not null && IsIndexDispatcher(method)).ToArray();
        if (dispatchers.Length < 2)
        {
            _lastUnboxFailure = $"only {dispatchers.Length} property dispatchers were found";
            return false;
        }
        var unboxTargets = dispatchers
            .Where(dispatcher => dispatcher is not null)
            .Select(dispatcher => GetSingleCallTarget(dispatcher!))
            .Where(target => target is not null)
            .Select(target => (Method: target!, Type: target!.Body?.Instructions.FirstOrDefault(instruction => instruction.OpCode.Code == Code.Unbox)?.Operand as ITypeDefOrRef))
            .Where(candidate => candidate.Type is not null)
            .ToArray();
        if (unboxTargets.Length != 1)
            return false;
        var targetType = unboxTargets[0].Type!;
        var getterTargets = dispatchers
            .Where(dispatcher => dispatcher is not null)
            .Select(dispatcher => GetSingleCallTarget(dispatcher!))
            .Where(target => target is not null)
            .SelectMany(target => target!.Body?.Instructions.Where(instruction => instruction.OpCode.Code is Code.Call or Code.Callvirt).Select(instruction => instruction.Operand as IMethod) ?? [])
            .Where(method => method?.DeclaringType?.FullName == targetType.FullName && method.MethodSig is { Params.Count: 0, RetType.ElementType: not ElementType.Void })
            .DistinctBy(method => method!.MDToken.Raw)
            .ToArray();
        if (unboxTargets.Length != 1 || getterTargets.Length != 1)
        {
            var callTargets = dispatchers.Where(dispatcher => dispatcher is not null).Select(dispatcher => dispatcher!).SelectMany(GetDispatcherCallTargets).DistinctBy(method => method.MDToken.Raw).ToArray();
            var unboxMethods = callTargets.Select(target => (Method: target, Type: target.Body?.Instructions.FirstOrDefault(instruction => instruction.OpCode.Code == Code.Unbox)?.Operand as ITypeDefOrRef)).Where(candidate => candidate.Type is not null).ToArray();
            if (unboxMethods.Length == 1)
            {
                var candidateType = unboxMethods[0].Type!;
                var candidateGetters = callTargets.Where(target => target.DeclaringType.FullName == candidateType.FullName && target.MethodSig is { Params.Count: 0, RetType.ElementType: not ElementType.Void } && target.Name.String.StartsWith("get_", StringComparison.Ordinal)).ToArray();
                if (candidateGetters.Length == 1)
                {
                    valueType = candidateType;
                    getter = candidateGetters[0];
                    return true;
                }
                _lastUnboxFailure = $"unbox type {candidateType.FullName} had getter candidates: {string.Join('|', candidateGetters.Select(item => item.FullName))}";
            }
            else
                _lastUnboxFailure = $"unbox methods: {string.Join('|', unboxMethods.Select(item => $"{item.Method.FullName}->{item.Type?.FullName}"))}";
        }
        if (getterTargets.Length != 1)
        {
            _lastUnboxFailure = $"primary getter candidates: {string.Join('|', getterTargets.Select(item => item?.FullName))}";
            return false;
        }
        valueType = targetType;
        getter = getterTargets[0]!;
        return true;
    }

    private static IEnumerable<MethodDef> GetDispatcherCallTargets(MethodDef dispatcher)
    {
        if (!dispatcher.IsStatic || !dispatcher.HasBody)
            yield break;
        var instructions = dispatcher.Body!.Instructions;
        var switchInstruction = instructions.FirstOrDefault(instruction => instruction.OpCode.Code == Code.Switch && instruction.Operand is Instruction[]);
        if (switchInstruction?.Operand is not Instruction[] labels)
            yield break;
        foreach (var label in labels)
        {
            var start = instructions.IndexOf(label);
            if (start < 0)
                continue;
            var end = labels.Select(instructions.IndexOf).Where(index => index > start).DefaultIfEmpty(instructions.Count).Min();
            for (var index = start; index < end; index++)
                if (instructions[index].OpCode.Code is Code.Call or Code.Callvirt && (instructions[index].Operand as IMethod)?.ResolveMethodDef() is { } target)
                    yield return target;
        }
    }

    private static bool TryGetUnboxedPropertyReturnType(Instruction[] handler, out TypeSig returnType)
    {
        returnType = null!;
        if (!TryGetVmUnboxProperty(handler, out var valueType, out var getter) || getter.MethodSig is not { } signature)
            return false;
        returnType = signature.RetType;
        if (returnType.ElementType != ElementType.Var || valueType.ToTypeSig() is not GenericInstSig instantiatedType)
            return true;
        var parameterIndex = ((GenericVar)returnType).Number;
        if (parameterIndex < (uint)instantiatedType.GenericArguments.Count)
            returnType = instantiatedType.GenericArguments[(int)parameterIndex];
        return true;
    }

    private static MethodDef? GetSingleCallTarget(MethodDef dispatcher)
    {
        if (!dispatcher.IsStatic || !dispatcher.HasBody)
            return null;
        var instructions = dispatcher.Body!.Instructions;
        var switchInstruction = instructions.FirstOrDefault(instruction => instruction.OpCode.Code == Code.Switch && instruction.Operand is Instruction[]);
        if (switchInstruction?.Operand is not Instruction[] targets)
            return null;
        var methods = new HashSet<MethodDef>();
        foreach (var label in targets)
        {
            var start = instructions.IndexOf(label);
            if (start < 0)
                continue;
            var end = targets.Select(instructions.IndexOf).Where(index => index > start).DefaultIfEmpty(instructions.Count).Min();
            foreach (var called in instructions.Skip(start).Take(end - start).Where(instruction => instruction.OpCode.Code is Code.Call or Code.Callvirt).Select(instruction => (instruction.Operand as IMethod)?.ResolveMethodDef()))
                if (called is not null)
                    methods.Add(called);
        }
        return methods.Count == 1 ? methods.Single() : null;
    }

    private static bool HasEvaluationStackArrayAccess(IEnumerable<Instruction> body) => body.Any(instruction => instruction.OpCode.Code == Code.Ldelema && instruction.Operand is ITypeDefOrRef type && type.FullName == "System.Int64");

    private static int StackValueReadCount(IEnumerable<Instruction> body)
    {
        var instructions = body.ToArray();
        var reads = 0;
        for (var index = 0; index < instructions.Length; index++)
        {
            if (instructions[index].OpCode.Code != Code.Ldelema || instructions[index].Operand is not ITypeDefOrRef type || type.FullName != "System.Int64")
                continue;
            if (index + 2 < instructions.Length && instructions[index + 1].OpCode.Code == Code.Conv_U && instructions[index + 2].OpCode.Code is Code.Ldind_I or Code.Ldind_I4 or Code.Ldind_I8 or Code.Ldind_U4)
                reads++;
        }
        return reads;
    }

    private static string? FirstElementAddress(IEnumerable<Instruction> body) => body.FirstOrDefault(instruction => instruction.OpCode.Code == Code.Ldelema)?.Operand is ITypeDefOrRef type ? type.FullName : null;

    private static Operation ClassifyObjectTransfer(Instruction[] body, MethodDef method)
    {
        if (TryGetStackPointerDelta(method, body, out var stackPointerDelta) && stackPointerDelta != 0)
            return stackPointerDelta > 0 ? Operation.LoadObject : Operation.StoreObject;

        var arrays = new Dictionary<Local, int>();
        var evaluationStackCapacities = new Dictionary<int, int>();
        for (var index = 1; index + 1 < method.Body!.Instructions.Count; index++)
        {
            var instruction = method.Body.Instructions[index];
            if (instruction.OpCode.Code != Code.Newarr || instruction.Operand is not ITypeDefOrRef type || !TryGetInt(method.Body.Instructions[index - 1], out var length))
                continue;
            if (type.FullName == "System.Object" && TryGetStoredLocal(method.Body.Instructions[index + 1], method.Body, out var local))
                arrays[local] = length;
            else if (type.FullName is "System.Byte" or "System.Int64")
                evaluationStackCapacities[length] = evaluationStackCapacities.GetValueOrDefault(length) + 1;
        }
        var stackCapacity = evaluationStackCapacities.OrderByDescending(pair => pair.Value).FirstOrDefault().Key;
        var stackCandidates = arrays.Where(pair => pair.Value == stackCapacity).Select(pair => pair.Key).ToArray();
        var stackArray = stackCandidates.Length == 1 ? stackCandidates[0] : null;
        var elementIndex = Array.FindIndex(body, instruction => instruction.OpCode.Code == Code.Ldelem_Ref);
        for (var index = elementIndex - 1; index >= 0; index--)
            if (TryGetLoadedLocal(body[index], method.Body!, out var sourceArray) && arrays.ContainsKey(sourceArray))
                return ReferenceEquals(sourceArray, stackArray) ? Operation.StoreObject : Operation.LoadObject;
        return Operation.Unsupported;
    }

    private static bool HasCodePointerRead(IEnumerable<Instruction> body) => body.Any(instruction => instruction.OpCode.Code == Code.Ldind_I4);

    private static bool HasBytecodeCursorRead(IEnumerable<Instruction> body, (Local Base, Local Offset)? cursorPair)
    {
        if (cursorPair is not { } pair)
            return false;
        var instructions = body.ToArray();
        for (var index = 0; index + 3 < instructions.Length; index++)
        {
            if (instructions[index].OpCode.Code is not (Code.Ldloc or Code.Ldloc_S) || !ReferenceEquals(instructions[index].Operand, pair.Base))
                continue;
            var offsetIndex = index + 1;
            if (offsetIndex + 2 < instructions.Length && instructions[offsetIndex].OpCode.Code is Code.Ldc_I4 or Code.Ldc_I4_S && instructions[offsetIndex + 1].OpCode.Code == Code.Add)
                offsetIndex += 2;
            if (
                offsetIndex + 2 < instructions.Length
                && instructions[offsetIndex].OpCode.Code is (Code.Ldloc or Code.Ldloc_S)
                && ReferenceEquals(instructions[offsetIndex].Operand, pair.Offset)
                && instructions[offsetIndex + 1].OpCode.Code == Code.Add
                && instructions[offsetIndex + 2].OpCode.Code == Code.Ldind_I4
            )
                return true;
        }
        return false;
    }

    private static bool HasSharedBranchDispatch(IEnumerable<Instruction> handler, MethodDef method, Instruction loopHeader)
    {
        var instructions = method.Body!.Instructions;
        var loopIndex = instructions.IndexOf(loopHeader);
        var cursorPair = FindBytecodeCursorPair(instructions);
        if (loopIndex < 0 || cursorPair is null)
            return false;

        foreach (var branch in handler.Where(instruction => instruction.OpCode.Code is Code.Br or Code.Br_S && instruction.Operand is Instruction))
        {
            var targetIndex = instructions.IndexOf((Instruction)branch.Operand);
            if (targetIndex <= loopIndex || targetIndex + 4 >= instructions.Count)
                continue;
            if (HasBytecodeCursorRead(instructions.Skip(targetIndex).Take(16), cursorPair))
                return true;
        }
        return false;
    }

    private static bool TryGetStackPointerAdjustment(IEnumerable<Instruction> body, out int adjustment)
    {
        var instructions = body.ToArray();
        for (var index = 0; index + 3 < instructions.Length; index++)
        {
            if (
                instructions[index].OpCode.Code is not (Code.Ldloc or Code.Ldloc_S)
                || instructions[index + 1].OpCode.Code is not (Code.Ldc_I4 or Code.Ldc_I4_S or Code.Ldc_I4_1 or Code.Ldc_I4_2 or Code.Ldc_I4_3)
                || instructions[index + 2].OpCode.Code != Code.Sub
                || instructions[index + 3].OpCode.Code is not (Code.Stloc or Code.Stloc_S)
                || !ReferenceEquals(instructions[index].Operand, instructions[index + 3].Operand)
                || !TryGetInt(instructions[index + 1], out adjustment)
            )
                continue;
            return true;
        }
        adjustment = 0;
        return false;
    }

    private static bool TryGetStackPointerDelta(MethodDef method, IEnumerable<Instruction> handlerBody, out int delta)
    {
        delta = 0;
        var all = method.Body!.Instructions;
        var pointerCandidates = new Dictionary<Local, int>();
        for (var index = 2; index < all.Count; index++)
        {
            if (all[index].OpCode.Code != Code.Ldelema || all[index].Operand is not ITypeDefOrRef elementType || elementType.FullName != "System.Int64" || !TryGetLoadedLocal(all[index - 1], method.Body, out var pointer) || !TryGetLoadedLocal(all[index - 2], method.Body, out _))
                continue;
            pointerCandidates[pointer] = pointerCandidates.GetValueOrDefault(pointer) + 1;
        }
        if (pointerCandidates.Count == 0)
            return false;
        var stackPointer = pointerCandidates.OrderByDescending(pair => pair.Value).First().Key;
        var instructions = handlerBody.ToArray();
        for (var index = 0; index + 3 < instructions.Length; index++)
        {
            if (
                !TryGetLoadedLocal(instructions[index], method.Body, out var local)
                || !ReferenceEquals(local, stackPointer)
                || !TryGetInt(instructions[index + 1], out var amount)
                || instructions[index + 2].OpCode.Code is not (Code.Add or Code.Sub)
                || !TryGetStoredLocal(instructions[index + 3], method.Body, out var stored)
                || !ReferenceEquals(stored, stackPointer)
            )
                continue;
            delta = instructions[index + 2].OpCode.Code == Code.Add ? amount : -amount;
            return true;
        }
        return false;
    }

    private static int CountOperands(IEnumerable<Instruction> body, Operation operation, Local streamCursor, (Local Base, Local Offset)? cursorPair)
    {
        if (operation == Operation.LoadString)
            return 0;
        if (operation == Operation.Branch)
            return 1;
        if (operation == Operation.Switch)
            return -1;
        if (operation is Operation.ConditionalBranch or Operation.EqualBranch)
            return 2;
        if (operation == Operation.LoadIndirectU1)
            return CountCursorAdvances(body.ToList(), streamCursor);
        if (operation is Operation.LoadInt64 or Operation.LoadFloat64)
            return CountCursorAdvances(body.ToList(), streamCursor);
        if (
            operation
            is Operation.StoreElementI1
                or Operation.StoreElementI2
                or Operation.StoreElementI4
                or Operation.StoreElementRef
                or Operation.LoadElementI4
                or Operation.LoadElementR8
                or Operation.LoadElementRef
                or Operation.ArrayLength
                or Operation.LoadIndirectU1
                or Operation.LoadToken
                or Operation.Return
                or Operation.Duplicate
                or Operation.CheckedAdd
                or Operation.CheckedMultiply
                or Operation.And
                or Operation.Or
                or Operation.ShiftLeft
                or Operation.ShiftRight
                or Operation.ShiftRightUnsigned
        )
            return 0;
        if (operation is Operation.Add or Operation.Xor or Operation.Subtract or Operation.Multiply or Operation.Divide or Operation.Remainder or Operation.LessThan or Operation.LessThanUnsigned or Operation.GreaterThan or Operation.GreaterThanUnsigned or Operation.Equal)
            return CountEncodedOperandCount(body, streamCursor, cursorPair);
        if (operation is Operation.ConvertInt32 or Operation.ConvertInt64)
            return CountEncodedOperandCount(body, streamCursor, cursorPair);
        if (operation is Operation.NewArray or Operation.Pop or Operation.Throw)
            return 0;

        return CountEncodedOperandCount(body, streamCursor, cursorPair);
    }

    private static int CountEncodedOperandCount(IEnumerable<Instruction> body, Local streamCursor, (Local Base, Local Offset)? cursorPair)
    {
        if (cursorPair is { } pair)
        {
            var maxDisplacement = -1;
            var bodyInstructions = body.ToArray();
            for (var index = 0; index + 3 < bodyInstructions.Length; index++)
            {
                if (bodyInstructions[index].OpCode.Code is not (Code.Ldloc or Code.Ldloc_S) || !ReferenceEquals(bodyInstructions[index].Operand, pair.Base))
                    continue;
                var displacement = 0;
                var offsetIndex = index + 1;
                if (offsetIndex + 2 < bodyInstructions.Length && bodyInstructions[offsetIndex].OpCode.Code is Code.Ldc_I4 or Code.Ldc_I4_S && bodyInstructions[offsetIndex + 1].OpCode.Code == Code.Add && TryGetInt(bodyInstructions[offsetIndex], out displacement))
                    offsetIndex += 2;
                if (
                    offsetIndex + 2 >= bodyInstructions.Length
                    || bodyInstructions[offsetIndex].OpCode.Code is not (Code.Ldloc or Code.Ldloc_S)
                    || !ReferenceEquals(bodyInstructions[offsetIndex].Operand, pair.Offset)
                    || bodyInstructions[offsetIndex + 1].OpCode.Code != Code.Add
                    || bodyInstructions[offsetIndex + 2].OpCode.Code is not (Code.Ldind_I4 or Code.Ldind_I1 or Code.Ldind_U1 or Code.Ldind_I8)
                    || displacement < 0
                    || displacement % 8 != 0
                )
                    continue;
                maxDisplacement = Math.Max(maxDisplacement, displacement);
            }
            if (maxDisplacement >= 0)
                return maxDisplacement / 8 + 1;
        }
        return CountCursorAdvances(body.ToList(), streamCursor);
    }

    private static (Local Base, Local Offset)? FindBytecodeCursorPair(IList<Instruction> instructions)
    {
        var counts = new Dictionary<(Local Base, Local Offset), int>();
        for (var index = 0; index + 3 < instructions.Count; index++)
        {
            if (
                instructions[index].OpCode.Code is not (Code.Ldloc or Code.Ldloc_S)
                || instructions[index + 1].OpCode.Code is not (Code.Ldloc or Code.Ldloc_S)
                || instructions[index + 2].OpCode.Code != Code.Add
                || instructions[index + 3].OpCode.Code is not (Code.Ldind_I1 or Code.Ldind_U1 or Code.Ldind_I4 or Code.Ldind_I8)
                || instructions[index].Operand is not Local baseLocal
                || instructions[index + 1].Operand is not Local offsetLocal
            )
                continue;
            var pair = (baseLocal, offsetLocal);
            counts[pair] = counts.GetValueOrDefault(pair) + 1;
        }
        return counts.Count == 0 ? null : counts.OrderByDescending(pair => pair.Value).First().Key;
    }

    private static int CountCursorAdvances(IList<Instruction> instructions, Local candidate)
    {
        var count = 0;
        for (var index = 0; index + 3 < instructions.Count; index++)
            if (
                instructions[index].OpCode.Code is Code.Ldloc or Code.Ldloc_S
                && ReferenceEquals(instructions[index].Operand, candidate)
                && instructions[index + 1].OpCode.Code is Code.Ldc_I4 or Code.Ldc_I4_S
                && TryGetInt(instructions[index + 1], out var advance)
                && advance is 8 or 16
                && instructions[index + 2].OpCode.Code == Code.Add
                && instructions[index + 3].OpCode.Code is Code.Stloc or Code.Stloc_S
                && ReferenceEquals(instructions[index + 3].Operand, candidate)
            )
                count += advance / 8;
        return count;
    }
}
