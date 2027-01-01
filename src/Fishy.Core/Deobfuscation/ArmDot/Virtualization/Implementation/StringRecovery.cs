using dnlib.DotNet;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private sealed record StaticDataPointer(FieldDef Field, int Offset);

    private bool TryFoldCharArrayString(List<VmInstruction> decoded)
    {
        var foldedAny = false;
        while (true)
        {
            var folded = false;
            for (var arrayIndex = 1; arrayIndex < decoded.Count; arrayIndex++)
            {
                var allocation = decoded[arrayIndex];
                if (
                    allocation.Operation != Operation.NewArray
                    || allocation.Handler.Body.FirstOrDefault(instruction => instruction.OpCode.Code == dnlib.DotNet.Emit.Code.Newarr)?.Operand is not ITypeDefOrRef elementType
                    || elementType.FullName != "System.Char"
                    || decoded[arrayIndex - 1].Operation != Operation.LoadConstant
                )
                    continue;

                var startIndex = arrayIndex - 1;
                string? literal;
                string failure;
                var callIndex = -1;
                try
                {
                    literal = TryEvaluateCharArray(decoded, startIndex, out callIndex);
                    if (literal is not null && callIndex >= startIndex)
                    {
                        var start = decoded[startIndex];
                        var end = decoded[callIndex];
                        var removed = callIndex - startIndex + 1;
                        var stringHandler = new Handler(start.Opcode, Operation.LoadString, start.Handler.Body, 0);
                        decoded.RemoveRange(startIndex, removed);
                        decoded.Insert(startIndex, new VmInstruction(start.Offset, start.Opcode, stringHandler, [], literal));
                        _diagnostics.Add($"char-array string initializer folded at bytecode offset {start.Offset} through {end.Offset} ({literal.Length} characters; {removed} VM instructions)");
                        foldedAny = true;
                        folded = true;
                        break;
                    }
                    failure = "string construction was not reached";
                }
                catch (InvalidOperationException exception)
                {
                    literal = null;
                    failure = exception.Message;
                }
                if (literal is null || callIndex < startIndex)
                {
                    var preview = string.Join(",", decoded.Skip(Math.Max(startIndex, callIndex - 12)).Take(40).Select(item => $"{item.Offset}:{item.Operation}({string.Join(',', item.Operands)}):{item.CallTarget?.FullName ?? string.Empty}"));
                    _diagnostics.Add($"char-array string initializer at bytecode offset {allocation.Offset} was not folded ({failure}; VM operations: {preview})");
                    continue;
                }
            }
            if (!folded)
                break;
        }
        return foldedAny;
    }

    private static void RemoveUnusedVirtualInitializers(List<VmInstruction> decoded)
    {
        var branchTargets = decoded.Where(item => item.Operation is Operation.Branch or Operation.ConditionalBranch or Operation.EqualBranch).SelectMany(item => item.Operands).ToHashSet();
        var objectReads = decoded
            .Where(item => item.Operation is Operation.LoadObject or Operation.LoadUnboxedProperty)
            .Select(item => item.Operation == Operation.LoadObject && item.Operands.Length > 0 ? item.Operands[0] : item.AuxiliarySlot)
            .Where(slot => slot.HasValue)
            .Select(slot => slot!.Value)
            .ToHashSet();

        for (var index = decoded.Count - 3; index >= 0; index--)
        {
            var load = decoded[index];
            var array = decoded[index + 1];
            var store = decoded[index + 2];
            if (
                load.Operation != Operation.LoadConstant
                || array.Operation != Operation.NewArray
                || store.Operation != Operation.StoreObject
                || load.Operands.Length == 0
                || store.Operands.Length == 0
                || array.Handler.Body.FirstOrDefault(instruction => instruction.OpCode.Code == dnlib.DotNet.Emit.Code.Newarr)?.Operand is not ITypeDefOrRef elementType
                || elementType.FullName != "System.Object"
                || objectReads.Contains(store.Operands[0])
                || branchTargets.Contains(load.Offset)
                || branchTargets.Contains(array.Offset)
                || branchTargets.Contains(store.Offset)
            )
                continue;
            decoded.RemoveRange(index, 3);
        }

        var sbyteReads = decoded.Where(item => item.Operation == Operation.LoadSByte && item.Operands.Length > 0).Select(item => item.Operands[0]).ToHashSet();
        for (var index = decoded.Count - 2; index >= 0; index--)
        {
            var load = decoded[index];
            var store = decoded[index + 1];
            if (load.Operation != Operation.LoadConstant || store.Operation != Operation.StoreSByte || store.Operands.Length == 0 || sbyteReads.Contains(store.Operands[0]) || branchTargets.Contains(load.Offset) || branchTargets.Contains(store.Offset))
                continue;
            decoded.RemoveRange(index, 2);
        }
    }

    private static string? TryEvaluateCharArray(List<VmInstruction> decoded, int startIndex, out int callIndex)
    {
        callIndex = -1;
        var objects = new Dictionary<int, object?>();
        var stack = new List<object?>();
        var currentIndex = startIndex;
        VmInstruction? currentItem = null;

        string? Fail()
        {
            var recent = string.Join(",", decoded.Skip(Math.Max(startIndex, currentIndex - 12)).Take(20).Select(item => $"{item.Offset}:{item.Operation}({string.Join(',', item.Operands)})"));
            throw new InvalidOperationException($"evaluation stopped at {(currentItem is null ? "prefix" : $"{currentItem.Offset}:{currentItem.Operation}")} with stack [{string.Join(',', stack.Select(value => value?.GetType().Name ?? "null"))}] (near: {recent})");
        }

        for (var index = 0; index < startIndex; index++)
        {
            currentIndex = index;
            var item = decoded[index];
            currentItem = item;
            if (
                item.Operation != Operation.NewArray
                || item.Handler.Body.FirstOrDefault(instruction => instruction.OpCode.Code == dnlib.DotNet.Emit.Code.Newarr)?.Operand is not ITypeDefOrRef type
                || type.FullName != "System.Object"
                || index == 0
                || decoded[index - 1].Operation != Operation.LoadConstant
                || decoded[index - 1].Operands.Length == 0
                || index + 1 >= decoded.Count
                || decoded[index + 1].Operation != Operation.StoreObject
                || decoded[index + 1].Operands.Length == 0
            )
                continue;
            var length = decoded[index - 1].Operands[0];
            var slot = decoded[index + 1].Operands[0];
            if (length < 0 || length > 4096 || slot < 0)
                return Fail();
            objects[slot] = new object?[length];
        }

        for (var index = startIndex; index < decoded.Count; index++)
        {
            currentIndex = index;
            var item = decoded[index];
            currentItem = item;
            switch (item.Operation)
            {
                case Operation.LoadConstant:
                    if (!TryGetOperand(item, out var constant))
                        return Fail();
                    stack.Add(constant);
                    break;
                case Operation.NewArray:
                    if (!TryPopInt(stack, out var length) || length < 0 || length > 4096 || item.Handler.Body.FirstOrDefault(instruction => instruction.OpCode.Code == dnlib.DotNet.Emit.Code.Newarr)?.Operand is not ITypeDefOrRef arrayType)
                        return Fail();
                    stack.Add(
                        arrayType.FullName switch
                        {
                            "System.Char" => new char[length],
                            "System.Object" => new object?[length],
                            _ => null,
                        }
                    );
                    if (stack[^1] is null)
                        return Fail();
                    break;
                case Operation.Duplicate:
                    if (stack.Count == 0)
                        return Fail();
                    stack.Add(stack[^1]);
                    break;
                case Operation.StoreObject:
                    if (item.Operands.Length == 0 || item.Operands[0] < 0 || stack.Count == 0)
                        return Fail();
                    objects[item.Operands[0]] = Pop(stack);
                    break;
                case Operation.LoadObject:
                    if (item.Operands.Length == 0 || !objects.TryGetValue(item.Operands[0], out var loadedObject))
                        return Fail();
                    stack.Add(loadedObject);
                    break;
                case Operation.StoreElementRef:
                    if (stack.Count < 3)
                        return Fail();
                    var referenceValue = Pop(stack);
                    if (!TryPopInt(stack, out var referenceIndex) || Pop(stack) is not object?[] referenceArray || (uint)referenceIndex >= (uint)referenceArray.Length)
                        return Fail();
                    referenceArray[referenceIndex] = referenceValue;
                    break;
                case Operation.LoadElementRef:
                    if (!TryGetArrayElement(stack, out var referenceArrayIndex, out var loadedReferenceIndex, out var referenceElement) || referenceElement is not object?[] elementArray || (uint)loadedReferenceIndex >= (uint)elementArray.Length)
                        return Fail();
                    stack.RemoveAt(referenceArrayIndex + 1);
                    stack[referenceArrayIndex] = elementArray[loadedReferenceIndex];
                    break;
                case Operation.LoadArrayElement:
                    if (!TryGetArrayElement(stack, out var typedArrayIndex, out var typedElementIndex, out var typedArray))
                        return Fail();
                    object? elementValue;
                    switch (typedArray)
                    {
                        case object?[] objectArray when (uint)typedElementIndex < (uint)objectArray.Length:
                            elementValue = objectArray[typedElementIndex];
                            break;
                        case char[] charArray when (uint)typedElementIndex < (uint)charArray.Length:
                            elementValue = (int)charArray[typedElementIndex];
                            break;
                        case byte[] byteArray when (uint)typedElementIndex < (uint)byteArray.Length:
                            elementValue = (int)byteArray[typedElementIndex];
                            break;
                        case short[] shortArray when (uint)typedElementIndex < (uint)shortArray.Length:
                            elementValue = (int)shortArray[typedElementIndex];
                            break;
                        case int[] intArray when (uint)typedElementIndex < (uint)intArray.Length:
                            elementValue = intArray[typedElementIndex];
                            break;
                        default:
                            return Fail();
                    }
                    stack.RemoveAt(typedArrayIndex + 1);
                    stack[typedArrayIndex] = elementValue;
                    break;
                case Operation.StoreArrayElement:
                    if (!TryGetArrayStore(stack, out var typedStoreIndex, out var typedStoreValue, out var typedStoreArrayIndex, out var typedStoreIndexPosition, out var typedStoreValuePosition, out var typedStoreArray))
                        return Fail();
                    switch (typedStoreArray)
                    {
                        case object?[] objectArray when (uint)typedStoreIndex < (uint)objectArray.Length:
                            objectArray[typedStoreIndex] = typedStoreValue;
                            break;
                        case char[] charArray when (uint)typedStoreIndex < (uint)charArray.Length && TryConvertArrayValue(typedStoreValue, out var charValue):
                            charArray[typedStoreIndex] = (char)charValue;
                            break;
                        case byte[] byteArray when (uint)typedStoreIndex < (uint)byteArray.Length && TryConvertArrayValue(typedStoreValue, out var byteValue):
                            byteArray[typedStoreIndex] = (byte)byteValue;
                            break;
                        case short[] shortArray when (uint)typedStoreIndex < (uint)shortArray.Length && TryConvertArrayValue(typedStoreValue, out var shortValue):
                            shortArray[typedStoreIndex] = (short)shortValue;
                            break;
                        case int[] intArray when (uint)typedStoreIndex < (uint)intArray.Length && TryConvertArrayValue(typedStoreValue, out var intValue):
                            intArray[typedStoreIndex] = intValue;
                            break;
                        default:
                            return Fail();
                    }
                    RemoveStackValues(stack, typedStoreArrayIndex, typedStoreIndexPosition, typedStoreValuePosition);
                    break;
                case Operation.StoreElementI2:
                    var hasCharStore = TryGetArrayStore(stack, out var charStoreIndex, out var charStoreValue, out var charArrayIndex, out var charStoreIndexPosition, out var charStoreValuePosition, out var charStoreArray) && charStoreArray is char[];
                    if (!hasCharStore)
                    {
                        charStoreArray = objects.Values.OfType<char[]>().FirstOrDefault();
                        charStoreIndexPosition = stack.Count - 2;
                        charStoreValuePosition = stack.Count - 1;
                        charArrayIndex = -1;
                        charStoreIndex = charStoreIndexPosition >= 0 && stack[charStoreIndexPosition] is int fallbackIndex ? fallbackIndex : -1;
                        charStoreValue = charStoreValuePosition >= 0 ? stack[charStoreValuePosition] : null;
                    }
                    if (charStoreArray is not char[] chars || (uint)charStoreIndex >= (uint)chars.Length || !TryConvertArrayValue(charStoreValue, out var charElementValue))
                        return Fail();
                    chars[charStoreIndex] = (char)(ushort)charElementValue;
                    stack.Clear();
                    break;
                case Operation.LoadStaticFieldAddress:
                    if (stack.Count == 0 || !(item.CallTarget is not null && TryGetDirectAddressTarget(item.CallTarget, out var field) || TryResolveStaticDataField(item.Handler, out field)))
                        return Fail();
                    _ = Pop(stack);
                    stack.Add(new StaticDataPointer(field, 0));
                    break;
                case Operation.Add:
                    if (stack.Count < 2)
                        return Fail();
                    var right = Pop(stack);
                    var left = Pop(stack);
                    if (left is StaticDataPointer pointer && right is int offset)
                        stack.Add(pointer with { Offset = checked(pointer.Offset + offset) });
                    else if (left is int leftInt && right is int rightInt)
                        stack.Add(unchecked(leftInt + rightInt));
                    else
                        return Fail();
                    break;
                case Operation.Xor:
                    if (!TryPopInt(stack, out var rightXor) || !TryPopInt(stack, out var leftXor))
                        return Fail();
                    stack.Add(leftXor ^ rightXor);
                    break;
                case Operation.LoadIndirectU1:
                    if (stack.Count == 0 || Pop(stack) is not StaticDataPointer data || data.Field.InitialValue is not { Length: > 0 } bytes || (uint)data.Offset >= (uint)bytes.Length)
                        return Fail();
                    stack.Add((int)bytes[data.Offset]);
                    break;
                case Operation.ConvertInt32:
                    if (stack.Count == 0 || stack[^1] is not int)
                        return Fail();
                    break;
                case Operation.Call:
                    if (IsCharArrayStringConstruction(item.CallTarget) || item.Handler.Body.Any(instruction => instruction.Operand is IMethod target && IsCharArrayStringConstruction(target)))
                    {
                        var result = stack.Count > 0 ? Pop(stack) as char[] : objects.Values.OfType<char[]>().LastOrDefault();
                        if (result is null)
                            return Fail();
                        callIndex = index;
                        return new string(result);
                    }
                    if (
                        item.CallTarget?.MethodSig is { RetType: not null } callSignature
                        && TryGetStackKind(callSignature.RetType, out var callResultKind)
                        && callResultKind is StackKind.NativeInt or StackKind.ManagedPointer
                        && (TryResolveStaticDataField(item.Handler, out var callDataField) || TryGetDirectAddressTarget(item.CallTarget, out callDataField))
                    )
                    {
                        var argumentCount = callSignature.Params.Count + (item.CallTarget.MethodSig.HasThis ? 1 : 0);
                        if (stack.Count < argumentCount)
                            return Fail();
                        stack.RemoveRange(stack.Count - argumentCount, argumentCount);
                        stack.Add(new StaticDataPointer(callDataField, 0));
                        break;
                    }
                    return Fail();
                default:
                    return Fail();
            }
        }
        return Fail();
    }

    private static bool IsCharArrayStringConstruction(IMethod? target)
    {
        if (target?.MethodSig is not { Params.Count: 1 } signature || signature.Params[0].FullName != "System.Char[]")
            return false;
        return signature.RetType.FullName == "System.String" || target.Name.String == ".ctor" && target.DeclaringType?.FullName == "System.String";
    }

    private static bool TryResolveStaticDataField(Handler handler, out FieldDef field)
    {
        field = null!;
        var direct = handler.Body.Select(instruction => instruction.Operand as IMethod).FirstOrDefault(target => target is not null && TryGetDirectAddressTarget(target, out _));
        if (direct is not null && TryGetDirectAddressTarget(direct, out field))
            return true;
        var dispatcher = handler.Body.Select(instruction => instruction.Operand as IMethod).Select(target => target?.ResolveMethodDef()).FirstOrDefault(candidate => candidate is not null && TryGetSingleAddressTarget(candidate, out _));
        if (dispatcher is null || !TryGetSingleAddressTarget(dispatcher, out var target))
            return false;
        field = target.ResolveFieldDef()!;
        return field is not null;
    }

    private static bool TryGetDirectAddressTarget(IMethod method, out FieldDef field)
    {
        field = null!;
        var target = method.ResolveMethodDef();
        if (target?.HasBody != true)
            return false;
        var instructions = target.Body!.Instructions;
        var address = instructions.Where(instruction => instruction.OpCode.Code == dnlib.DotNet.Emit.Code.Ldsflda).Select(instruction => (instruction.Operand as IField)?.ResolveFieldDef()).FirstOrDefault(candidate => candidate is not null);
        if (address is null || instructions.Any(instruction => instruction.OpCode.Code is not (dnlib.DotNet.Emit.Code.Nop or dnlib.DotNet.Emit.Code.Ldsflda or dnlib.DotNet.Emit.Code.Ret)))
            return false;
        field = address;
        return true;
    }

    private static bool TryGetOperand(VmInstruction item, out int value)
    {
        value = 0;
        if (item.Operands.Length == 0)
            return false;
        value = item.Operands[0];
        return true;
    }

    private static bool TryPopInt(List<object?> stack, out int value)
    {
        value = 0;
        if (stack.Count == 0 || stack[^1] is not int integer)
            return false;
        stack.RemoveAt(stack.Count - 1);
        value = integer;
        return true;
    }

    private static bool TryConvertArrayValue(object? value, out int integer)
    {
        switch (value)
        {
            case int intValue:
                integer = intValue;
                return true;
            case char charValue:
                integer = charValue;
                return true;
            case byte byteValue:
                integer = byteValue;
                return true;
            case short shortValue:
                integer = shortValue;
                return true;
            default:
                integer = 0;
                return false;
        }
    }

    private static bool TryGetArrayElement(List<object?> stack, out int arrayIndex, out int elementIndex, out object? array)
    {
        for (var index = stack.Count - 2; index >= 0; index--)
        {
            var candidateArray = stack[index];
            if (stack[index + 1] is not int candidateIndex || candidateArray is not object?[])
                continue;
            arrayIndex = index;
            elementIndex = candidateIndex;
            array = candidateArray;
            return true;
        }
        arrayIndex = -1;
        elementIndex = 0;
        array = null;
        return false;
    }

    private static bool TryGetArrayStore(List<object?> stack, out int elementIndex, out object? value, out int arrayIndex, out int indexPosition, out int valuePosition, out object? array)
    {
        for (var pass = 0; pass < 2; pass++)
        for (var valueIndex = stack.Count - 1; valueIndex >= 2; valueIndex--)
        {
            if (stack[valueIndex - 1] is not int candidateIndex)
                continue;
            for (var arrayPosition = valueIndex - 2; arrayPosition >= 0; arrayPosition--)
            {
                var candidateArray = stack[arrayPosition];
                if (pass == 0 ? candidateArray is not char[] : candidateArray is not (object?[] or byte[] or short[] or int[]))
                    continue;
                elementIndex = candidateIndex;
                value = stack[valueIndex];
                arrayIndex = arrayPosition;
                indexPosition = valueIndex - 1;
                valuePosition = valueIndex;
                array = candidateArray;
                return true;
            }
        }
        elementIndex = 0;
        value = null;
        arrayIndex = -1;
        indexPosition = -1;
        valuePosition = -1;
        array = null;
        return false;
    }

    private static void RemoveStackValues(List<object?> stack, int first, int second, int third)
    {
        foreach (var index in new[] { first, second, third }.OrderDescending())
            stack.RemoveAt(index);
    }

    private static object? Pop(List<object?> stack)
    {
        var value = stack[^1];
        stack.RemoveAt(stack.Count - 1);
        return value;
    }
}
