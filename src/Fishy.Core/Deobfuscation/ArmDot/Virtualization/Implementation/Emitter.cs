using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private sealed record VmEmissionContext(
        MethodDef Method,
        CilBody Body,
        VmInstruction Vm,
        VmInstruction? NextVm,
        List<StackKind> State,
        Local[] IntLocals,
        Local[] Int64Locals,
        Local[] SByteLocals,
        Local[] ObjectLocals,
        Local[] DoubleLocals,
        Local? ObjectArgumentArray,
        Local? IntArgumentArray,
        Local? SByteArgumentArray,
        Func<int, StackKind, Local> StackLocal,
        IReadOnlyDictionary<int, Instruction> Labels,
        IList<Instruction> Instructions
    )
    {
        public int Depth => State.Count;
    }

    private static bool Emit(MethodDef method, List<VmInstruction> decoded, Local[] intLocals, Local[] sbyteLocals, Local[] objectLocals, Local[] doubleLocals, CilBody output, out string reason)
    {
        if (!TryBuildStackStates(method, decoded, out var states, out reason))
            return false;

        var labels = decoded.ToDictionary(instruction => instruction.Offset, _ => Instruction.Create(OpCodes.Nop));
        var stackLocals = new Dictionary<(int Depth, StackKind Kind), Local>();
        Local StackLocal(int depth, StackKind kind)
        {
            var key = (depth, kind);
            if (stackLocals.TryGetValue(key, out var existing))
                return existing;
            var type = kind switch
            {
                StackKind.Object => method.Module.CorLibTypes.Object,
                StackKind.Int64 => method.Module.CorLibTypes.Int64,
                StackKind.Float32 => method.Module.CorLibTypes.Single,
                StackKind.Float64 => method.Module.CorLibTypes.Double,
                StackKind.NativeInt => method.Module.CorLibTypes.IntPtr,
                StackKind.ManagedPointer => decoded.Select(item => item.CallTarget?.MethodSig?.RetType).FirstOrDefault(returnType => returnType?.ElementType == ElementType.ByRef) ?? method.Module.CorLibTypes.IntPtr,
                StackKind.TypedReference => method.Module.CorLibTypes.TypedReference,
                StackKind.ValueType => decoded.Select(item => item.CallTarget?.MethodSig?.RetType).FirstOrDefault(returnType => returnType is not null && TryGetStackKind(returnType, out var returnKind) && returnKind == StackKind.ValueType) ?? method.Module.CorLibTypes.Object,
                _ => method.Module.CorLibTypes.Int32,
            };
            var created = new Local(type);
            output.Variables.Add(created);
            stackLocals.Add(key, created);
            return created;
        }

        var instructions = output.Instructions;
        var int64Locals = CreateVirtualInt64Locals(method, decoded, output);
        for (var argumentIndex = 0; argumentIndex < method.MethodSig.Params.Count && argumentIndex < int64Locals.Length; argumentIndex++)
        {
            if (method.MethodSig.Params[argumentIndex].FullName is not ("System.Int64" or "System.UInt64"))
                continue;
            var parameterIndex = method.IsStatic ? argumentIndex : argumentIndex + 1;
            instructions.Add(Instruction.Create(OpCodes.Ldarg, method.Parameters[parameterIndex]));
            instructions.Add(Instruction.Create(OpCodes.Stloc, int64Locals[argumentIndex]));
        }
        var needsObjectArgumentArray = NeedsVirtualArrayArgument(decoded, states, "System.Object[]");
        var needsIntArgumentArray = NeedsVirtualArrayArgument(decoded, states, "System.Int32[]");
        var needsSByteArgumentArray = NeedsVirtualArrayArgument(decoded, states, "System.SByte[]");
        var objectLocalSlots = decoded.Where(item => item.Operation == Operation.StoreObject && item.Operands.Length > 0).Select(item => item.Operands[0]).ToHashSet();
        var objectArgumentArray = needsObjectArgumentArray ? CreateVirtualArgumentArray(method, objectLocals, method.Module.CorLibTypes.Object, output, instructions, isObjectArray: true) : null;
        var intArgumentArray = needsIntArgumentArray ? CreateVirtualArgumentArray(method, intLocals, method.Module.CorLibTypes.Int32, output, instructions, isObjectArray: false) : null;
        var sbyteArgumentArray = needsSByteArgumentArray ? CreateVirtualArgumentArray(method, sbyteLocals, method.Module.CorLibTypes.SByte, output, instructions, isObjectArray: false) : null;
        for (var vmIndex = 0; vmIndex < decoded.Count; vmIndex++)
        {
            var vm = decoded[vmIndex];
            if (!states.ContainsKey(vm.Offset))
                continue;
            var state = states[vm.Offset];
            var depth = state.Count;
            instructions.Add(labels[vm.Offset]);
            var nextVm =
                vm.FallthroughOffset is { } fallthroughOffset ? decoded.FirstOrDefault(item => item.Offset == fallthroughOffset)
                : vmIndex + 1 < decoded.Count ? decoded[vmIndex + 1]
                : null;
            var opcodeContext = new VmEmissionContext(method, output, vm, nextVm, state, intLocals, int64Locals, sbyteLocals, objectLocals, doubleLocals, objectArgumentArray, intArgumentArray, sbyteArgumentArray, StackLocal, labels, instructions);
            switch (vm.Operation)
            {
                case Operation.Nop:
                    if (!EmitNop(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.LoadConstant:
                    if (!EmitLoadConstant(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.LoadInt64:
                    if (!EmitLoadInt64(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.LoadFloat64:
                    if (!EmitLoadFloat64(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.LoadDouble:
                    if (!EmitLoadDouble(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.StoreDouble:
                    if (!EmitStoreDouble(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.StoreInt64:
                    if (!EmitStoreInt64(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.Duplicate:
                    if (!EmitDuplicate(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.LoadString:
                    if (!EmitLoadString(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.LoadNull:
                    instructions.Add(Instruction.Create(OpCodes.Ldnull));
                    instructions.Add(Instruction.Create(OpCodes.Stloc, StackLocal(state.Count, StackKind.Object)));
                    break;
                case Operation.NewArray:
                    if (!EmitNewArray(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.LoadInt:
                    if (!EmitLoadInt(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.StoreInt:
                    if (!EmitStoreInt(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.LoadSByte:
                    if (!EmitLoadSByte(vm, state, sbyteLocals, StackLocal, instructions, out reason))
                        return false;
                    break;
                case Operation.StoreSByte:
                    if (!EmitStoreSByte(vm, state, sbyteLocals, StackLocal, instructions, out reason))
                        return false;
                    break;
                case Operation.LoadObject:
                    if (!EmitLoadObject(vm, method, state, objectLocals, objectArgumentArray, objectLocalSlots, StackLocal, instructions, out reason))
                        return false;
                    break;
                case Operation.StoreObject:
                    if (!EmitStoreObject(vm, state, objectLocals, objectArgumentArray, StackLocal, instructions, out reason))
                        return false;
                    break;
                case Operation.StoreField:
                    if (!EmitStoreField(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.LoadField:
                    if (!EmitLoadField(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.StoreStaticField:
                    if (!EmitStoreStaticField(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.LoadStaticField:
                    if (!EmitLoadStaticField(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.LoadStaticFieldAddress:
                    if (!EmitLoadStaticFieldAddress(vm, state, StackLocal, instructions, out reason))
                        return false;
                    break;
                case Operation.LoadUnboxedProperty:
                    if (!EmitLoadUnboxedProperty(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.LoadFunctionPointer:
                    if (!EmitLoadFunctionPointer(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.Box:
                    if (!EmitBox(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.Add:
                    if (!EmitAdd(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.CheckedAdd:
                    if (!EmitNumericBinary(opcodeContext, OpCodes.Add_Ovf, out reason))
                        return false;
                    break;
                case Operation.CheckedAddUnsigned:
                    if (!EmitNumericBinary(opcodeContext, OpCodes.Add_Ovf_Un, out reason))
                        return false;
                    break;
                case Operation.CheckedMultiply:
                    if (!EmitNumericBinary(opcodeContext, OpCodes.Mul_Ovf, out reason))
                        return false;
                    break;
                case Operation.CheckedMultiplyUnsigned:
                    if (!EmitNumericBinary(opcodeContext, OpCodes.Mul_Ovf_Un, out reason))
                        return false;
                    break;
                case Operation.CheckedSubtract:
                    if (!EmitNumericBinary(opcodeContext, OpCodes.Sub_Ovf, out reason))
                        return false;
                    break;
                case Operation.CheckedSubtractUnsigned:
                    if (!EmitNumericBinary(opcodeContext, OpCodes.Sub_Ovf_Un, out reason))
                        return false;
                    break;
                case Operation.And:
                    if (!EmitNumericBinary(opcodeContext, OpCodes.And, out reason))
                        return false;
                    break;
                case Operation.Or:
                    if (!EmitNumericBinary(opcodeContext, OpCodes.Or, out reason))
                        return false;
                    break;
                case Operation.ShiftLeft:
                    if (!EmitNumericBinary(opcodeContext, OpCodes.Shl, out reason))
                        return false;
                    break;
                case Operation.ShiftRight:
                    if (!EmitNumericBinary(opcodeContext, OpCodes.Shr, out reason))
                        return false;
                    break;
                case Operation.ShiftRightUnsigned:
                    if (!EmitNumericBinary(opcodeContext, OpCodes.Shr_Un, out reason))
                        return false;
                    break;
                case Operation.Subtract:
                    if (!EmitSubtract(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.Xor:
                    if (!EmitXor(state, StackLocal, instructions, out reason))
                        return false;
                    break;
                case Operation.Multiply:
                    if (!EmitMultiply(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.Divide:
                    if (!EmitDivide(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.DivideUnsigned:
                    if (!EmitNumericBinary(opcodeContext, OpCodes.Div_Un, out reason))
                        return false;
                    break;
                case Operation.Remainder:
                    if (!EmitRemainder(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.RemainderUnsigned:
                    if (!EmitNumericBinary(opcodeContext, OpCodes.Rem_Un, out reason))
                        return false;
                    break;
                case Operation.LessThan:
                    if (!EmitLessThan(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.LessThanUnsigned:
                    if (!EmitNumericBinary(opcodeContext, OpCodes.Clt_Un, out reason))
                        return false;
                    break;
                case Operation.GreaterThan:
                    if (!EmitNumericBinary(opcodeContext, OpCodes.Cgt, out reason))
                        return false;
                    break;
                case Operation.GreaterThanUnsigned:
                    if (!EmitNumericBinary(opcodeContext, OpCodes.Cgt_Un, out reason))
                        return false;
                    break;
                case Operation.Equal:
                    if (!EmitEqual(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.ConvertInt32:
                    if (!EmitConvertInt32(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.ConvertInt64:
                    if (!EmitConvertInt64(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.Negate:
                    if (!EmitNegate(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.BitwiseNot:
                    if (!EmitBitwiseNot(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.ArrayLength:
                    if (!EmitArrayLength(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.LoadArrayElement:
                    if (!EmitArrayElement(opcodeContext, load: true, out reason))
                        return false;
                    break;
                case Operation.StoreArrayElement:
                    if (!EmitArrayElement(opcodeContext, load: false, out reason))
                        return false;
                    break;
                case Operation.LoadElementR8:
                    if (!EmitLoadElementR8(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.LoadToken:
                    if (!EmitLoadToken(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.LoadElementI4:
                    if (!EmitLoadElementI4(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.StoreElementI4:
                    if (!EmitStoreElementI4(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.Pop:
                    if (!EmitPop(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.Throw:
                    if (!EmitThrow(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.StoreElementI2:
                    if (!EmitStoreElementI2(state, StackLocal, instructions, out reason))
                        return false;
                    break;
                case Operation.StoreElementI1:
                    if (!EmitStoreElementI1(state, StackLocal, instructions, out reason))
                        return false;
                    break;
                case Operation.StoreElementRef:
                    if (!EmitStoreElementRef(state, StackLocal, instructions, out reason))
                        return false;
                    break;
                case Operation.LoadElementRef:
                    if (!EmitLoadElementRef(state, StackLocal, instructions, out reason))
                        return false;
                    break;
                case Operation.LoadIndirectU1:
                    if (!EmitLoadIndirectU1(state, StackLocal, instructions, out reason))
                        return false;
                    break;
                case Operation.Branch:
                    if (!EmitBranch(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.ConditionalBranch:
                    if (!EmitConditionalBranch(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.EqualBranch:
                    if (!EmitEqualBranch(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.Switch:
                    if (!EmitSwitch(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.Call:
                    if (!EmitCallOpcode(opcodeContext, out reason))
                        return false;
                    break;
                case Operation.Return:
                    if (!EmitReturn(opcodeContext, out reason))
                        return false;
                    break;
                default:
                    reason = $"unsupported VM operation {vm.Operation}";
                    return false;
            }
        }

        if (instructions.Count == 0 || instructions[^1].OpCode.Code is not (Code.Ret or Code.Throw))
        {
            reason = "recovered control flow does not end in a return";
            return false;
        }
        reason = string.Empty;
        return true;
    }

    private static bool EmitLoadSlot(MethodDef method, int slot, Local[] locals, IList<Instruction> instructions)
    {
        if (slot < 0)
            return false;
        var stackKind = locals.Length > 0 && TryGetStackKind(locals[0].Type, out var localKind) ? localKind : StackKind.Int32;
        var typedArguments = GetArgumentsOfKind(method, stackKind);
        if ((uint)slot < (uint)typedArguments.Length)
        {
            instructions.Add(Instruction.Create(OpCodes.Ldarg, typedArguments[slot]));
            return true;
        }
        var local = slot - typedArguments.Length;
        if ((uint)local >= (uint)locals.Length)
            return false;
        instructions.Add(Instruction.Create(OpCodes.Ldloc, locals[local]));
        return true;
    }

    private static bool EmitStoreSlot(MethodDef method, int slot, Local[] locals, IList<Instruction> instructions, Local value)
    {
        if (slot < 0)
            return false;
        var stackKind = locals.Length > 0 && TryGetStackKind(locals[0].Type, out var localKind) ? localKind : StackKind.Int32;
        var typedArguments = GetArgumentsOfKind(method, stackKind);
        instructions.Add(Instruction.Create(OpCodes.Ldloc, value));
        if ((uint)slot < (uint)typedArguments.Length)
        {
            instructions.Add(Instruction.Create(OpCodes.Starg, typedArguments[slot]));
            return true;
        }
        var local = slot - typedArguments.Length;
        if ((uint)local >= (uint)locals.Length)
            return false;
        instructions.Add(Instruction.Create(OpCodes.Stloc, locals[local]));
        return true;
    }

    private static Parameter[] GetArgumentsOfKind(MethodDef method, StackKind kind) => method.Parameters.Where(parameter => !parameter.IsHiddenThisParameter && TryGetStackKind(parameter.Type, out var parameterKind) && parameterKind == kind).ToArray();

    private static bool EmitLoadObject(MethodDef method, int slot, Local[] locals, Local? objectArgumentArray, bool preferLocal, IList<Instruction> instructions)
    {
        if (slot < 0)
            return false;
        if (objectArgumentArray is not null)
        {
            if ((uint)slot >= (uint)locals.Length)
                return false;
            instructions.Add(Instruction.Create(OpCodes.Ldloc, objectArgumentArray));
            instructions.Add(Instruction.Create(OpCodes.Ldc_I4, slot));
            instructions.Add(Instruction.Create(OpCodes.Ldelem_Ref));
            return true;
        }
        if (preferLocal)
        {
            if ((uint)slot >= (uint)locals.Length)
                return false;
            instructions.Add(Instruction.Create(OpCodes.Ldloc, locals[slot]));
            return true;
        }
        var referenceArguments = method.Parameters.Where(parameter => !parameter.IsHiddenThisParameter && IsReferenceType(parameter.Type)).ToArray();
        if ((uint)slot < (uint)referenceArguments.Length)
        {
            instructions.Add(Instruction.Create(OpCodes.Ldarg, referenceArguments[slot]));
            return true;
        }
        if (!method.IsStatic && slot == referenceArguments.Length)
        {
            instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
            return true;
        }
        if ((uint)slot >= (uint)locals.Length)
            return false;
        instructions.Add(Instruction.Create(OpCodes.Ldloc, locals[slot]));
        return true;
    }

    private static bool NeedsVirtualArrayArgument(IReadOnlyList<VmInstruction> decoded, IReadOnlyDictionary<int, List<StackKind>> states, string arrayType)
    {
        foreach (var item in decoded)
        {
            if (item.Operation != Operation.Call || item.CallTarget?.MethodSig is not { } signature || !states.TryGetValue(item.Offset, out var state))
                continue;
            var virtualByRefParameters = signature.Params.Where(parameter => parameter.ElementType == ElementType.ByRef && HasVirtualByRefSlot(item.Handler, parameter));
            if (arrayType == "System.Object[]" && virtualByRefParameters.Any(parameter => TryGetStackKind(parameter.Next!, out var kind) && kind is StackKind.Object or StackKind.ValueType))
                return true;
            if (arrayType == "System.Int32[]" && virtualByRefParameters.Any(parameter => TryGetStackKind(parameter.Next!, out var kind) && kind == StackKind.Int32))
                return true;
            var parameters = signature.Params;
            var baseDepth = state.Count - parameters.Count - (signature.HasThis ? 1 : 0);
            if (baseDepth < 0)
                continue;
            var firstParameter = baseDepth + (signature.HasThis ? 1 : 0);
            for (var index = 0; index < parameters.Count; index++)
                if (parameters[index].FullName == arrayType && state[firstParameter + index] == StackKind.Int32)
                    return true;
        }
        return false;
    }

    private static Local CreateVirtualArgumentArray(MethodDef method, Local[] values, TypeSig elementType, CilBody body, IList<Instruction> instructions, bool isObjectArray)
    {
        var array = new Local(new SZArraySig(elementType));
        body.Variables.Add(array);
        instructions.Add(Instruction.Create(OpCodes.Ldc_I4, values.Length));
        instructions.Add(Instruction.Create(OpCodes.Newarr, elementType.ToTypeDefOrRef()));
        instructions.Add(Instruction.Create(OpCodes.Stloc, array));
        for (var index = 0; index < values.Length; index++)
        {
            instructions.Add(Instruction.Create(OpCodes.Ldloc, array));
            instructions.Add(Instruction.Create(OpCodes.Ldc_I4, index));
            if (isObjectArray)
            {
                var referenceArguments = method.Parameters.Where(parameter => !parameter.IsHiddenThisParameter && IsReferenceType(parameter.Type)).ToArray();
                if ((uint)index < (uint)referenceArguments.Length)
                    instructions.Add(Instruction.Create(OpCodes.Ldarg, referenceArguments[index]));
                else if (!method.IsStatic && index == referenceArguments.Length)
                    instructions.Add(Instruction.Create(OpCodes.Ldarg_0));
                else
                    instructions.Add(Instruction.Create(OpCodes.Ldloc, values[index]));
            }
            else
                instructions.Add(Instruction.Create(OpCodes.Ldloc, values[index]));
            instructions.Add(
                Instruction.Create(
                    isObjectArray
                        ? OpCodes.Stelem_Ref
                        : elementType.ElementType switch
                        {
                            ElementType.I1 or ElementType.U1 or ElementType.Boolean => OpCodes.Stelem_I1,
                            ElementType.I2 or ElementType.U2 or ElementType.Char => OpCodes.Stelem_I2,
                            ElementType.I8 or ElementType.U8 => OpCodes.Stelem_I8,
                            ElementType.R4 => OpCodes.Stelem_R4,
                            ElementType.R8 => OpCodes.Stelem_R8,
                            ElementType.I or ElementType.U => OpCodes.Stelem_I,
                            _ => OpCodes.Stelem_I4,
                        }
                )
            );
        }
        return array;
    }

    private static bool EmitCall(
        IMethod target,
        Handler handler,
        IReadOnlyList<StackKind> state,
        Func<int, StackKind, Local> stackLocal,
        Local[] objectLocals,
        Local[] intLocals,
        Local? objectArgumentArray,
        Local? intArgumentArray,
        Local? sbyteArgumentArray,
        CilBody body,
        IList<Instruction> instructions,
        out string reason
    )
    {
        reason = string.Empty;
        var signature = target.MethodSig;
        if (signature is null)
        {
            reason = "call target has no method signature";
            return false;
        }
        var expected = new List<(StackKind Kind, TypeSig Type)>();
        if (signature.HasThis)
            expected.Add((StackKind.Object, target.DeclaringType?.ToTypeSig() ?? target.Module.CorLibTypes.Object));
        foreach (var parameter in signature.Params)
        {
            if (!TryGetStackKind(parameter, out var kind))
            {
                reason = $"call target parameter type '{parameter.FullName}' is unsupported";
                return false;
            }
            expected.Add((kind, parameter));
        }
        if (!TryMapCallArguments(target, expected.Select(parameter => parameter.Type).ToArray(), state, handler, out var argumentMap))
        {
            reason = "call target consumes more VM values than are on the stack or needs an unsupported omitted argument";
            return false;
        }
        var baseDepth = argumentMap.Where(index => index >= 0).DefaultIfEmpty(state.Count).Min();
        var byRefWritebacks = new List<(Local Array, Local Slot, Local Value, TypeSig Type, bool IsObjectArray, Local[] Locals)>();
        for (var index = 0; index < expected.Count; index++)
        {
            var actualIndex = argumentMap[index];
            if (actualIndex < 0)
            {
                if (actualIndex == ImplicitVirtualObjectArgument)
                {
                    instructions.Add(Instruction.Create(OpCodes.Ldloc, stackLocal(Math.Max(0, state.Count - 1), StackKind.Object)));
                    instructions.Add(Instruction.Create(OpCodes.Castclass, expected[index].Type.ToTypeDefOrRef()));
                    continue;
                }
                EmitDefaultCallArgument(expected[index].Type, instructions);
                continue;
            }
            var actualKind = state[actualIndex];
            var arrayCoercion = actualKind == StackKind.Int32 && expected[index].Type.FullName is "System.Object[]" or "System.Int32[]" or "System.SByte[]";
            var slotDistance = 0;
            var virtualByRefSlot = expected[index].Type.ElementType == ElementType.ByRef && actualKind == StackKind.Int32 && TryGetVirtualByRefSlotDistance(handler, expected[index].Type, out slotDistance) && slotDistance <= state.Count && state[state.Count - slotDistance] == StackKind.Int32;
            if (
                actualKind != expected[index].Kind
                && !arrayCoercion
                && !virtualByRefSlot
                && !(expected[index].Kind == StackKind.ValueType && actualKind == StackKind.Object)
                && !(expected[index].Kind == StackKind.NativeInt && actualKind == StackKind.Object)
                && !(expected[index].Kind == StackKind.NativeInt && actualKind == StackKind.Int32)
                && !(expected[index].Kind == StackKind.Int32 && actualKind == StackKind.NativeInt)
            )
            {
                reason = "call target parameter types do not match VM stack values";
                return false;
            }
            if (virtualByRefSlot)
            {
                var elementType = expected[index].Type.Next!;
                if (!TryGetStackKind(elementType, out var valueKind) || valueKind is not (StackKind.Int32 or StackKind.Object or StackKind.ValueType))
                {
                    reason = $"by-reference call parameter '{expected[index].Type.FullName}' cannot be mapped to a virtual local array";
                    return false;
                }
                var isObjectArray = valueKind is StackKind.Object or StackKind.ValueType;
                var array = isObjectArray ? objectArgumentArray : intArgumentArray;
                var virtualLocals = isObjectArray ? objectLocals : intLocals;
                if (array is null)
                {
                    reason = $"by-reference call parameter '{expected[index].Type.FullName}' has no reconstructed virtual-local array";
                    return false;
                }
                var slot = new Local(target.Module.CorLibTypes.Int32);
                body.Variables.Add(slot);
                instructions.Add(Instruction.Create(OpCodes.Ldloc, stackLocal(state.Count - slotDistance, StackKind.Int32)));
                instructions.Add(Instruction.Create(OpCodes.Stloc, slot));
                var value = new Local(elementType);
                body.Variables.Add(value);
                instructions.Add(Instruction.Create(OpCodes.Ldloc, array));
                instructions.Add(Instruction.Create(OpCodes.Ldloc, slot));
                instructions.Add(Instruction.Create(isObjectArray ? OpCodes.Ldelem_Ref : OpCodes.Ldelem_I4));
                if (isObjectArray && elementType.FullName != "System.Object")
                {
                    if (valueKind == StackKind.ValueType)
                        instructions.Add(Instruction.Create(OpCodes.Unbox_Any, elementType.ToTypeDefOrRef()));
                    else
                        instructions.Add(Instruction.Create(OpCodes.Castclass, elementType.ToTypeDefOrRef()));
                }
                instructions.Add(Instruction.Create(OpCodes.Stloc, value));
                instructions.Add(Instruction.Create(OpCodes.Ldloca, value));
                byRefWritebacks.Add((array, slot, value, elementType, isObjectArray, virtualLocals));
            }
            else if (arrayCoercion)
            {
                var argumentArray = expected[index].Type.FullName switch
                {
                    "System.Object[]" => objectArgumentArray,
                    "System.SByte[]" => sbyteArgumentArray,
                    _ => intArgumentArray,
                };
                if (argumentArray is null)
                {
                    reason = $"call target array argument '{expected[index].Type.FullName}' has no reconstructed virtual-local array";
                    return false;
                }
                instructions.Add(Instruction.Create(OpCodes.Ldloc, argumentArray));
            }
            else
            {
                instructions.Add(Instruction.Create(OpCodes.Ldloc, stackLocal(actualIndex, actualKind)));
                if (expected[index].Type.FullName is "System.Object[]" or "System.Int32[]")
                    instructions.Add(Instruction.Create(OpCodes.Castclass, expected[index].Type.ToTypeDefOrRef()));
            }
            if (!virtualByRefSlot && actualKind == StackKind.Object && expected[index].Kind == StackKind.ValueType)
                instructions.Add(Instruction.Create(OpCodes.Unbox_Any, expected[index].Type.ToTypeDefOrRef()));
            else if (!virtualByRefSlot && actualKind == StackKind.Object && expected[index].Kind == StackKind.NativeInt)
                instructions.Add(Instruction.Create(OpCodes.Unbox_Any, expected[index].Type.ToTypeDefOrRef()));
            else if (!virtualByRefSlot && actualKind != expected[index].Kind)
                instructions.Add(Instruction.Create(expected[index].Kind == StackKind.NativeInt ? OpCodes.Conv_I : OpCodes.Conv_I4));
        }
        instructions.Add(Instruction.Create(OpCodes.Call, target));
        if (signature.RetType.ElementType != ElementType.Void)
        {
            if (!TryGetStackKind(signature.RetType, out var returnKind))
            {
                reason = $"call target return type '{signature.RetType.FullName}' is unsupported";
                return false;
            }
            var consumedCount = argumentMap.Count(index => index >= 0);
            var preservedSlots = GetPreservedCallSlots(signature, state, baseDepth, consumedCount);
            instructions.Add(Instruction.Create(OpCodes.Stloc, stackLocal(baseDepth + preservedSlots.Length, returnKind)));
        }
        foreach (var writeback in byRefWritebacks)
        {
            instructions.Add(Instruction.Create(OpCodes.Ldloc, writeback.Array));
            instructions.Add(Instruction.Create(OpCodes.Ldloc, writeback.Slot));
            instructions.Add(Instruction.Create(OpCodes.Ldloc, writeback.Value));
            if (writeback.IsObjectArray)
            {
                if (TryGetStackKind(writeback.Type, out var valueKind) && valueKind == StackKind.ValueType)
                    instructions.Add(Instruction.Create(OpCodes.Box, writeback.Type.ToTypeDefOrRef()));
                instructions.Add(Instruction.Create(OpCodes.Stelem_Ref));
            }
            else
                instructions.Add(Instruction.Create(OpCodes.Stelem_I4));
            EmitVirtualLocalWriteBack(writeback.Slot, writeback.Value, writeback.Type, writeback.IsObjectArray, writeback.Locals, instructions);
        }
        return true;
    }

    private static void EmitDefaultCallArgument(TypeSig type, IList<Instruction> instructions)
    {
        if (type.ElementType is ElementType.I8 or ElementType.U8)
            instructions.Add(Instruction.Create(OpCodes.Ldc_I8, 0L));
        else if (type.ElementType == ElementType.R4)
            instructions.Add(Instruction.Create(OpCodes.Ldc_R4, 0f));
        else if (type.ElementType == ElementType.R8)
            instructions.Add(Instruction.Create(OpCodes.Ldc_R8, 0d));
        else if (type.ElementType is ElementType.Class or ElementType.Object or ElementType.String or ElementType.Array or ElementType.SZArray)
            instructions.Add(Instruction.Create(OpCodes.Ldnull));
        else
        {
            instructions.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            if (type.ElementType is ElementType.I or ElementType.U)
                instructions.Add(Instruction.Create(type.ElementType == ElementType.I ? OpCodes.Conv_I : OpCodes.Conv_U));
        }
    }

    private static void EmitVirtualLocalWriteBack(Local slot, Local value, TypeSig valueType, bool isObjectArray, Local[] virtualLocals, IList<Instruction> instructions)
    {
        if (virtualLocals.Length == 0)
            return;

        var end = Instruction.Create(OpCodes.Nop);
        var cases = virtualLocals.Select(_ => Instruction.Create(OpCodes.Nop)).ToArray();
        instructions.Add(Instruction.Create(OpCodes.Ldloc, slot));
        instructions.Add(Instruction.Create(OpCodes.Switch, cases));
        instructions.Add(Instruction.Create(OpCodes.Br, end));
        for (var index = 0; index < virtualLocals.Length; index++)
        {
            var target = virtualLocals[index];
            instructions.Add(cases[index]);
            instructions.Add(Instruction.Create(OpCodes.Ldloc, value));
            if (target.Type.FullName != valueType.FullName)
            {
                if (!isObjectArray && target.Type.ElementType == ElementType.I)
                    instructions.Add(Instruction.Create(OpCodes.Conv_I));
                else if (target.Type.ElementType == ElementType.ValueType)
                    instructions.Add(Instruction.Create(OpCodes.Box, valueType.ToTypeDefOrRef()));
                else if (valueType.ElementType == ElementType.Object || valueType.ElementType == ElementType.Class || valueType.ElementType == ElementType.String)
                    instructions.Add(Instruction.Create(OpCodes.Castclass, target.Type.ToTypeDefOrRef()));
            }
            instructions.Add(Instruction.Create(OpCodes.Stloc, target));
            instructions.Add(Instruction.Create(OpCodes.Br, end));
        }
        instructions.Add(end);
    }

    private static bool TryBuildStackStates(MethodDef method, List<VmInstruction> decoded, out Dictionary<int, List<StackKind>> states, out string reason)
    {
        states = [];
        reason = string.Empty;
        if (decoded.Count == 0)
            return false;
        var indexByOffset = decoded.Select((item, index) => (item.Offset, index)).ToDictionary(item => item.Offset, item => item.index);
        states[decoded[0].Offset] = [];
        var pending = new Queue<int>();
        var recentStates = new List<string>();
        pending.Enqueue(decoded[0].Offset);
        while (pending.Count > 0)
        {
            var offset = pending.Dequeue();
            var index = indexByOffset[offset];
            var item = decoded[index];
            var result = states[offset].ToList();
            recentStates.Add($"{offset}:{item.Operation}[{string.Join(",", result)}]" + (item.CallTarget is null ? string.Empty : $"=>{item.CallTarget.FullName}"));
            var callResolved = false;
            if (item.Operation == Operation.Call && item.CallTargetCandidates is { Length: > 0 } candidates)
            {
                foreach (var candidate in candidates)
                {
                    var candidateItem = item with { CallTarget = candidate };
                    var candidateState = states[offset].ToList();
                    if (!ApplyCall(method, candidateItem, candidateState, out _))
                        continue;
                    item = candidateItem;
                    decoded[index] = item;
                    result = candidateState;
                    callResolved = true;
                    break;
                }
            }
            if (!callResolved && !ApplyStackEffect(method, item, result, out reason))
            {
                if (item.Operation == Operation.Call && item.CallTargetCandidates is { Length: > 1 } alternatives)
                    reason += $" (call candidates: {string.Join(" | ", alternatives.Select(candidate => candidate.FullName))})";
                reason = $"VM stack analysis failed at bytecode offset {offset} (opcode {item.Opcode}/{item.Operation}): {reason} (recent states: {string.Join(";", recentStates.TakeLast(12))})";
                return false;
            }
            recentStates[^1] += $"=>[{string.Join(',', result)}]";
            foreach (var successor in GetSuccessors(decoded, index, item))
            {
                if (!indexByOffset.ContainsKey(successor))
                {
                    reason =
                        $"branch target {successor} from bytecode offset {offset} ({item.Operation}, operands {string.Join(',', item.Operands)}) is not an instruction boundary; nearby instructions: {string.Join(';', decoded.Where(candidate => Math.Abs(candidate.Offset - successor) <= 24).Select(candidate => $"{candidate.Offset}:{candidate.Operation}"))}";
                    return false;
                }
                var incoming = IsDiscardableVoidReturnTail(method, decoded, indexByOffset[successor]) ? [] : result;
                if (!states.TryGetValue(successor, out var prior))
                {
                    states[successor] = incoming.ToList();
                    pending.Enqueue(successor);
                    continue;
                }
                if (!prior.SequenceEqual(incoming))
                {
                    reason = $"control-flow from bytecode offset {offset} ({item.Operation} {string.Join(',', item.Operands)}) reaches bytecode offset {successor} with incompatible VM stack types ({string.Join(',', prior)} vs {string.Join(',', incoming)})";
                    return false;
                }
            }
        }
        return true;
    }

    private static bool IsDiscardableVoidReturnTail(MethodDef method, IReadOnlyList<VmInstruction> decoded, int index)
    {
        if (method.MethodSig?.RetType.ElementType != ElementType.Void)
            return false;
        for (var cursor = index; cursor < decoded.Count; cursor++)
        {
            if (decoded[cursor].Operation == Operation.Return)
                return true;
            if (decoded[cursor].Operation != Operation.Nop)
                return false;
        }
        return false;
    }

    private static bool ApplyStackEffect(MethodDef method, VmInstruction item, List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        switch (item.Operation)
        {
            case Operation.Nop:
                return ApplyNop(out reason);
            case Operation.Branch:
                return ApplyBranch(out reason);
            case Operation.LoadInt:
                return ApplyLoadInt(state, out reason);
            case Operation.LoadSByte:
                return ApplyLoadSByte(state, out reason);
            case Operation.LoadConstant:
                return ApplyLoadConstant(state, out reason);
            case Operation.LoadInt64:
                return ApplyLoadInt64(state, out reason);
            case Operation.LoadFloat64:
                return ApplyLoadFloat64(state, out reason);
            case Operation.LoadDouble:
                return ApplyLoadDouble(item, state, out reason);
            case Operation.StoreDouble:
                return ApplyStoreDouble(item, state, out reason);
            case Operation.StoreInt64:
                return ApplyStoreInt64(item, state, out reason);
            case Operation.Duplicate:
                return ApplyDuplicate(state, out reason);
            case Operation.LoadString:
                return ApplyLoadString(state, out reason);
            case Operation.LoadNull:
                state.Add(StackKind.Object);
                return true;
            case Operation.LoadObject:
                return ApplyLoadObject(state, out reason);
            case Operation.NewArray:
                return ApplyNewArray(state, out reason);
            case Operation.LoadFunctionPointer:
                return ApplyLoadFunctionPointer(state, out reason);
            case Operation.LoadStaticField:
                return ApplyLoadStaticField(item, state, out reason);
            case Operation.LoadStaticFieldAddress:
                return ApplyLoadStaticFieldAddress(state, out reason);
            case Operation.LoadUnboxedProperty:
                return ApplyLoadUnboxedProperty(item, state, out reason);
            case Operation.LoadField:
                return ApplyLoadField(item, state, out reason);
            case Operation.StoreInt:
                return ApplyStoreInt(state, out reason);
            case Operation.StoreSByte:
                return ApplyStoreSByte(state, out reason);
            case Operation.StoreObject:
                return ApplyStoreObject(state, out reason);
            case Operation.StoreField:
                return ApplyStoreField(item, state, out reason);
            case Operation.StoreStaticField:
                return ApplyStoreStaticField(item, state, out reason);
            case Operation.ConvertInt32:
                return ApplyConvertInt32(state, out reason);
            case Operation.ConvertInt64:
                return ApplyConvertInt64(state, out reason);
            case Operation.Negate:
                return ApplyNegate(state, out reason);
            case Operation.BitwiseNot:
                return ApplyBitwiseNot(state, out reason);
            case Operation.ArrayLength:
                return ApplyArrayLength(state, out reason);
            case Operation.LoadArrayElement:
                return ApplyArrayElement(item, state, load: true, out reason);
            case Operation.StoreArrayElement:
                return ApplyArrayElement(item, state, load: false, out reason);
            case Operation.LoadElementR8:
                return ApplyLoadElementR8(state, out reason);
            case Operation.LoadToken:
                return ApplyLoadToken(state, out reason);
            case Operation.LoadElementI4:
                return ApplyLoadElementI4(state, out reason);
            case Operation.StoreElementI4:
                return ApplyStoreElementI4(state, out reason);
            case Operation.Pop:
                return ApplyPop(state, out reason);
            case Operation.Throw:
                return ApplyThrow(state, out reason);
            case Operation.StoreElementI2:
                return ApplyStoreElementI2(state, out reason);
            case Operation.StoreElementI1:
                return ApplyStoreElementI1(state, out reason);
            case Operation.StoreElementRef:
                return ApplyStoreElementRef(state, out reason);
            case Operation.LoadElementRef:
                return ApplyLoadElementRef(state, out reason);
            case Operation.LoadIndirectU1:
                return ApplyLoadIndirectU1(state, out reason);
            case Operation.Box:
                return ApplyBox(item, state, out reason);
            case Operation.Add:
                return ApplyAdd(item, state, out reason);
            case Operation.CheckedAdd:
                return ApplyNumericBinary(state, Operation.CheckedAdd, out reason);
            case Operation.CheckedAddUnsigned:
                return ApplyNumericBinary(state, Operation.CheckedAddUnsigned, out reason);
            case Operation.CheckedSubtract:
                return ApplyNumericBinary(state, Operation.CheckedSubtract, out reason);
            case Operation.CheckedSubtractUnsigned:
                return ApplyNumericBinary(state, Operation.CheckedSubtractUnsigned, out reason);
            case Operation.CheckedMultiply:
                return ApplyNumericBinary(state, Operation.CheckedMultiply, out reason);
            case Operation.CheckedMultiplyUnsigned:
                return ApplyNumericBinary(state, Operation.CheckedMultiplyUnsigned, out reason);
            case Operation.And:
                return ApplyNumericBinary(state, Operation.And, out reason);
            case Operation.Or:
                return ApplyNumericBinary(state, Operation.Or, out reason);
            case Operation.ShiftLeft:
                return ApplyNumericBinary(state, Operation.ShiftLeft, out reason);
            case Operation.ShiftRight:
                return ApplyNumericBinary(state, Operation.ShiftRight, out reason);
            case Operation.ShiftRightUnsigned:
                return ApplyNumericBinary(state, Operation.ShiftRightUnsigned, out reason);
            case Operation.Subtract:
                return ApplySubtract(state, out reason);
            case Operation.Multiply:
                return ApplyMultiply(state, out reason);
            case Operation.Divide:
                return ApplyDivide(state, out reason);
            case Operation.DivideUnsigned:
                return ApplyNumericBinary(state, Operation.DivideUnsigned, out reason);
            case Operation.Remainder:
                return ApplyRemainder(state, out reason);
            case Operation.RemainderUnsigned:
                return ApplyNumericBinary(state, Operation.RemainderUnsigned, out reason);
            case Operation.LessThan:
                return ApplyLessThan(state, out reason);
            case Operation.LessThanUnsigned:
            case Operation.GreaterThan:
            case Operation.GreaterThanUnsigned:
                return ApplyNumericBinary(state, item.Operation, out reason);
            case Operation.Equal:
                return ApplyEqual(state, out reason);
            case Operation.Xor:
                return ApplyXor(state, out reason);
            case Operation.ConditionalBranch:
                return ApplyConditionalBranch(method, item, state, out reason);
            case Operation.EqualBranch:
                return ApplyEqualBranch(state, out reason);
            case Operation.Switch:
                return ApplySwitch(state, out reason);
            case Operation.Call:
                return ApplyCall(method, item, state, out reason);
            case Operation.Return:
                return ApplyReturn(method, state, out reason);
            default:
                reason = $"unsupported operation {item.Operation}";
                return false;
        }
    }

    private static IEnumerable<int> GetSuccessors(IReadOnlyList<VmInstruction> decoded, int index, VmInstruction item)
    {
        if (item.Operation is Operation.Return or Operation.Throw)
            yield break;
        if (item.Operation == Operation.Branch)
        {
            yield return item.Operands[0];
            yield break;
        }
        if (item.Operation is Operation.ConditionalBranch or Operation.EqualBranch)
        {
            yield return item.Operands[0];
            yield return item.Operands[1];
            yield break;
        }
        if (item.Operation == Operation.Switch)
        {
            foreach (var target in item.Operands.Skip(1).Take(item.Operands[0]))
                yield return target;
            yield return item.Operands[^1];
            yield break;
        }
        if (item.FallthroughOffset is { } fallthroughOffset)
            yield return fallthroughOffset;
        else if (index + 1 < decoded.Count)
            yield return decoded[index + 1].Offset;
    }
}
