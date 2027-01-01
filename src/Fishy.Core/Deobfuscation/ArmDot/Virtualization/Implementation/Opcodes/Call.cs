using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private const int ImplicitVirtualObjectArgument = -2;

    private static bool EmitCallOpcode(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (
            context.Vm.CallTarget is null
            || !EmitCall(context.Vm.CallTarget, context.Vm.Handler, context.State, context.StackLocal, context.ObjectLocals, context.IntLocals, context.ObjectArgumentArray, context.IntArgumentArray, context.SByteArgumentArray, context.Body, context.Instructions, out reason)
        )
        {
            if (reason.Length == 0)
                reason = $"call target index {(context.Vm.Operands.Length == 0 ? "<missing>" : context.Vm.Operands[0])} could not be resolved from its dispatcher";
            return false;
        }
        return true;
    }

    private static bool ApplyCall(MethodDef method, VmInstruction item, List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (item.CallTarget?.MethodSig is not { } signature)
        {
            reason = "call target is unresolved";
            return false;
        }
        var parameters = new List<TypeSig>();
        if (signature.HasThis)
            parameters.Add(method.Module.CorLibTypes.Object);
        parameters.AddRange(signature.Params);
        if (!TryMapCallArguments(item.CallTarget, parameters, state, item.Handler, out var argumentMap))
        {
            reason = $"call target '{item.CallTarget.FullName}' parameters do not match VM stack [{string.Join(',', state)}]";
            return false;
        }
        var baseDepth = argumentMap.Where(index => index >= 0).DefaultIfEmpty(state.Count).Min();
        var consumedCount = argumentMap.Count(index => index >= 0);
        for (var index = 0; index < parameters.Count; index++)
        {
            if (argumentMap[index] < 0)
                continue;
            var actualIndex = argumentMap[index];
            var arrayCoercion = state[actualIndex] == StackKind.Int32 && parameters[index].FullName is "System.Object[]" or "System.Int32[]" or "System.SByte[]";
            var virtualByRefSlot =
                parameters[index].ElementType == ElementType.ByRef && state[actualIndex] == StackKind.Int32 && TryGetVirtualByRefSlotDistance(item.Handler, parameters[index], out var slotDistance) && slotDistance <= state.Count && state[state.Count - slotDistance] == StackKind.Int32;
            if (
                !TryGetStackKind(parameters[index], out var parameterKind)
                || state[actualIndex] != parameterKind
                    && !arrayCoercion
                    && !virtualByRefSlot
                    && !(parameterKind == StackKind.ValueType && state[actualIndex] == StackKind.Object)
                    && !(parameterKind == StackKind.NativeInt && state[actualIndex] == StackKind.Object)
                    && !(parameterKind == StackKind.NativeInt && state[actualIndex] == StackKind.Int32)
                    && !(parameterKind == StackKind.Int32 && state[actualIndex] == StackKind.NativeInt)
            )
            {
                reason = $"call target '{item.CallTarget.FullName}' parameters do not match VM stack [{string.Join(',', state)}]";
                return false;
            }
        }
        var preservedSlots = GetPreservedCallSlots(signature, state, baseDepth, consumedCount);
        var callValues = state.Skip(baseDepth).Take(consumedCount).ToArray();
        state.RemoveRange(baseDepth, consumedCount);
        foreach (var slot in preservedSlots)
            state.Insert(baseDepth++, callValues[slot]);
        if (signature.RetType.ElementType != ElementType.Void)
        {
            if (!TryGetStackKind(signature.RetType, out var returnKind))
            {
                reason = "call result type is unsupported";
                return false;
            }
            state.Add(returnKind);
        }
        return true;
    }

    private static int[] GetPreservedCallSlots(MethodSig signature, IReadOnlyList<StackKind> state, int baseDepth, int consumedCount)
    {
        if (
            signature.RetType.ElementType == ElementType.ByRef
            && signature.Params.Count == 4
            && signature.Params[2].FullName == "System.Object[]"
            && signature.Params[3].FullName == "System.SByte[]"
            && consumedCount == 4
            && state[baseDepth] == StackKind.Object
            && state[baseDepth + 1] == StackKind.Object
            && state[baseDepth + 2] == StackKind.Int32
            && state[baseDepth + 3] == StackKind.Int32
        )
            return [0, 2];
        if (
            signature.RetType.ElementType == ElementType.ByRef
            && signature.Params.Count == 4
            && signature.Params[2].FullName == "System.Object[]"
            && signature.Params[3].FullName == "System.SByte[]"
            && consumedCount == 3
            && state[baseDepth] == StackKind.Object
            && state[baseDepth + 1] == StackKind.Int32
            && state[baseDepth + 2] == StackKind.Int32
        )
            return [0, 1];
        return [];
    }

    private static bool TryMapCallArguments(IMethod target, IReadOnlyList<TypeSig> parameters, IReadOnlyList<StackKind> state, Handler handler, out int[] argumentMap)
    {
        argumentMap = [];
        if (state.Count >= parameters.Count)
        {
            argumentMap = Enumerable.Range(state.Count - parameters.Count, parameters.Count).ToArray();
            return true;
        }

        if (
            state.Count == 0
            && parameters.Count == 1
            && parameters[0].ElementType is ElementType.SZArray or ElementType.Array
            && handler.Body.Any(instruction => instruction.OpCode.Code == Code.Calli && instruction.Operand is MethodSig signature && signature.Params.Count == 1 && signature.Params[0].FullName == parameters[0].FullName)
            && handler
                .Body.Select((instruction, index) => (instruction, index))
                .Any(item => item.instruction.OpCode.Code == Code.Castclass && item.instruction.Operand is ITypeDefOrRef castType && castType.FullName == parameters[0].FullName && item.index > 0 && handler.Body.Take(item.index).TakeLast(4).Any(previous => previous.OpCode.Code == Code.Ldelem_Ref))
        )
        {
            // Some ArmDot proxy handlers fetch an array operand from the VM's object stack
            // directly, so it is absent from the abstract stack at the call opcode.
            argumentMap = [ImplicitVirtualObjectArgument];
            return true;
        }

        var definition = target.ResolveMethodDef();
        if (definition is null || state.Count < parameters.Count - 1)
            return false;
        for (var omitted = 0; omitted < parameters.Count; omitted++)
        {
            if (parameters[omitted].ElementType != ElementType.I && parameters[omitted].ElementType != ElementType.U)
                continue;
            if (!IsUnusedParameter(definition, omitted - (definition.IsStatic ? 0 : 1)))
                continue;
            var candidate = new int[parameters.Count];
            var baseDepth = state.Count - (parameters.Count - 1);
            var cursor = baseDepth;
            for (var index = 0; index < parameters.Count; index++)
                candidate[index] = index == omitted ? -1 : cursor++;
            argumentMap = candidate;
            return true;
        }
        return false;
    }

    private static bool IsUnusedParameter(MethodDef method, int parameterIndex)
    {
        if (parameterIndex < 0 || !method.HasBody)
            return false;
        foreach (var instruction in method.Body!.Instructions)
        {
            if (instruction.OpCode.Code is not (Code.Ldarg or Code.Ldarg_S or Code.Ldarg_0 or Code.Ldarg_1 or Code.Ldarg_2 or Code.Ldarg_3 or Code.Ldarga or Code.Ldarga_S or Code.Starg or Code.Starg_S))
                continue;
            if (instruction.GetParameter(method.Parameters).Index == parameterIndex + (method.IsStatic ? 0 : 1))
                return false;
        }
        return true;
    }

    private static bool HasVirtualByRefSlot(Handler handler, TypeSig parameter) => TryGetVirtualByRefSlotDistance(handler, parameter, out _);

    private static bool TryGetVirtualByRefSlotDistance(Handler handler, TypeSig parameter, out int slotDistance)
    {
        slotDistance = 0;
        if (parameter.ElementType != ElementType.ByRef || parameter.Next is not { } elementType)
            return false;
        var instructions = handler.Body;
        for (var callIndex = 0; callIndex < instructions.Length; callIndex++)
        {
            var call = instructions[callIndex];
            if (call.OpCode.Code is not (Code.Calli or Code.Call or Code.Callvirt))
                continue;
            var signature = call.Operand switch
            {
                MethodSig callSignature => callSignature,
                IMethod method => method.MethodSig,
                _ => null,
            };
            if (signature is null)
                continue;

            var byRefReturnProxy =
                signature.RetType.ElementType == ElementType.ByRef && signature.RetType.Next?.FullName == elementType.FullName && signature.Params.Any(type => type.FullName == "System.Object[]") && signature.Params.Any(type => type.FullName.EndsWith("[]", StringComparison.Ordinal));
            var virtualLocalByRef =
                signature.Params.Any(type => type.ElementType == ElementType.ByRef && type.Next?.FullName == elementType.FullName)
                && instructions.Take(callIndex).Any(instruction => instruction.OpCode.Code is Code.Unbox or Code.Unbox_Any && instruction.Operand is ITypeDefOrRef unboxedType && unboxedType.FullName == elementType.FullName);
            if (!byRefReturnProxy && !virtualLocalByRef)
                continue;

            for (var index = callIndex - 1; index >= Math.Max(0, callIndex - 16); index--)
            {
                if (instructions[index].OpCode.Code != Code.Ldind_I4)
                    continue;
                for (var cursor = index - 1; cursor >= Math.Max(0, index - 8); cursor--)
                {
                    if (instructions[cursor].OpCode.Code != Code.Sub)
                        continue;
                    for (var constantIndex = cursor - 1; constantIndex >= Math.Max(0, cursor - 3); constantIndex--)
                        if (TryGetInt(instructions[constantIndex], out var distance) && distance > 0)
                        {
                            slotDistance = distance;
                            return true;
                        }
                    break;
                }
            }
        }
        return false;
    }
}
