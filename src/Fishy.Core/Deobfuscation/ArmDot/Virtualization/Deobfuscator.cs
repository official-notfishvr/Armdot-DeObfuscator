using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Fishy.Infrastructure.Api;
using Fishy.Infrastructure.Implementation;
using Fishy.Processing.Api;

namespace Fishy.Deobfuscation.armdot;

[TransformCommand("deobfuscator", "virtualize", Order = 25, Aliases = ["armdot"], IncludeInFull = true)]
public sealed partial class VirtualizationDeobfuscator : ITransform
{
    private readonly List<string> _diagnostics = [];

    public string Name => "Armdot virtualization";
    public IReadOnlyList<string> Diagnostics => _diagnostics;

    public int Apply(ProcessingContext context)
    {
        _diagnostics.Clear();
        var methods = context.Module.GetTypes().SelectMany(type => type.Methods).ToArray();
        var candidates = new List<(MethodDef Method, CilBody Body)>();
        var protectedTargets = new HashSet<MethodDef>();
        var changed = 0;
        var resourceRecovery = RestoreEmbeddedResourceAssemblies(context.Module);
        if (resourceRecovery.Resources > 0)
        {
            changed += resourceRecovery.Resources;
            _diagnostics.Add($"restored {resourceRecovery.Resources} embedded resources from a verified XOR-decoded resource assembly");
        }
        if (resourceRecovery.ByteLoops > 0)
            changed += resourceRecovery.ByteLoops;
        var virtualizedProcessed = 0;
        foreach (var method in methods)
        {
            virtualizedProcessed++;
            context.ReportMethodProgress(Name, virtualizedProcessed, methods.Length, method.FullName);
            if (!method.HasBody || method.MethodSig is null)
                continue;

            var originalBody = method.Body!;
            var arrayDecodedBody = RewriteArrayBackedStateSwitches(originalBody, out var decodedArraySwitches);
            if (decodedArraySwitches > 0)
            {
                method.Body = arrayDecodedBody;
                if (Fishy.Deobfuscation.ArmDot.ControlFlow.ControlFlowDeobfuscator.HasValidStackDepths(method, out _, out var arrayStackFailure))
                {
                    changed += decodedArraySwitches;
                    _diagnostics.Add($"{method.FullName}: decoded {decodedArraySwitches} instruction(s) from a verified array-backed state switch");
                }
                else
                {
                    method.Body = originalBody;
                    _diagnostics.Add($"{method.FullName}: array-backed state switch rewrite reverted after stack/control-flow validation failed: {arrayStackFailure}");
                }
            }

            CilBody body;
            string reason;
            try
            {
                if (!TryRecover(method, out body, out reason))
                {
                    var foldedStringBuilderCalls = TryFoldStringBuilderCharacterRuns(method);
                    if (foldedStringBuilderCalls > 0)
                    {
                        changed += foldedStringBuilderCalls;
                        _diagnostics.Add($"{method.FullName}: folded {foldedStringBuilderCalls} constant StringBuilder character append(s)");
                        continue;
                    }
                    if (reason.Length > 0)
                    {
                        _diagnostics.Add($"{method.FullName}: {reason}");
                        ProtectDispatchTargets(method, protectedTargets);
                    }
                    continue;
                }
            }
            catch (Exception exception)
            {
                _diagnostics.Add($"{method.FullName}: VM recovery failed safely: {exception}");
                ProtectDispatchTargets(method, protectedTargets);
                continue;
            }
            candidates.Add((method, body));
            _diagnostics.Add($"{method.FullName}: recovered {body.Instructions.Count} CIL instructions from VM operations [{reason}]");
        }

        foreach (var (method, body) in candidates)
        {
            if (protectedTargets.Contains(method))
                continue;
            method.Body = body;
            changed++;
        }
        return changed;
    }

    private static void ProtectDispatchTargets(MethodDef method, ISet<MethodDef> protectedTargets)
    {
        if (!method.HasBody)
            return;
        var pending = new Queue<MethodDef>(method.Body!.Instructions.Where(instruction => instruction.OpCode.Code is Code.Call or Code.Callvirt).Select(instruction => (instruction.Operand as IMethod)?.ResolveMethodDef()).Where(target => target is not null).Select(target => target!));
        var visited = new HashSet<MethodDef>();
        while (pending.Count > 0)
        {
            var target = pending.Dequeue();
            if (!visited.Add(target))
                continue;
            var isDispatcher = IsIndexDispatcher(target) || target.Name.String.StartsWith("__ArmdotIndirectDispatch", StringComparison.Ordinal);
            if (isDispatcher)
            {
                protectedTargets.Add(target);
                var tableFields = target.Body?.Instructions.Where(instruction => instruction.OpCode.Code == Code.Ldsfld).Select(instruction => (instruction.Operand as IField)?.ResolveFieldDef()).Where(field => field is not null).ToHashSet() ?? [];
                if (tableFields.Count > 0)
                    foreach (var registrationMethod in method.Module.GetTypes().SelectMany(type => type.Methods).Where(candidate => candidate.HasBody))
                    {
                        var instructions = registrationMethod.Body!.Instructions;
                        for (var index = 0; index < instructions.Count; index++)
                        {
                            if (instructions[index].OpCode.Code != Code.Stelem_I)
                                continue;
                            var functionIndex = PreviousNonNop(instructions, index - 1);
                            var slotIndex = PreviousNonNop(instructions, functionIndex - 1);
                            var fieldIndex = PreviousNonNop(instructions, slotIndex - 1);
                            if (
                                functionIndex < 0
                                || slotIndex < 0
                                || fieldIndex < 0
                                || instructions[functionIndex].OpCode.Code != Code.Ldftn
                                || instructions[functionIndex].Operand is not IMethod function
                                || instructions[fieldIndex].OpCode.Code != Code.Ldsfld
                                || (instructions[fieldIndex].Operand as IField)?.ResolveFieldDef() is not { } table
                                || !tableFields.Contains(table)
                            )
                                continue;
                            if (function.ResolveMethodDef() is { } registeredTarget)
                                protectedTargets.Add(registeredTarget);
                        }
                    }
                foreach (var nested in target.Body?.Instructions.Where(instruction => instruction.OpCode.Code is Code.Call or Code.Callvirt).Select(instruction => (instruction.Operand as IMethod)?.ResolveMethodDef()).Where(candidate => candidate is not null).Select(candidate => candidate!) ?? [])
                    pending.Enqueue(nested);
            }
            else if (target.HasBody)
                protectedTargets.Add(target);
        }
    }

    private static int PreviousNonNop(IList<Instruction> instructions, int index)
    {
        while (index >= 0 && instructions[index].OpCode.Code == Code.Nop)
            index--;
        return index;
    }

    private bool TryRecover(MethodDef method, out CilBody recovered, out string reason)
    {
        recovered = null!;
        reason = string.Empty;
        var source = method.Body!;
        const int maximumLargeMethodLocals = 4_096;
        const int minimumLargeMethodInstructions = 8_192;
        if (source.Variables.Count > maximumLargeMethodLocals || source.Instructions.Count < 40 || source.Variables.Count > 64 && source.Instructions.Count < minimumLargeMethodInstructions)
            return false;

        var hasByteReads = source.Instructions.Any(instruction => instruction.OpCode.Code == Code.Ldind_I1);
        Local opcodeLocal = null!;
        Instruction loopHeader = null!;
        var hasInterpreterLoop = hasByteReads && TryFindOpcodeLocal(source, out opcodeLocal, out loopHeader);
        if (!hasInterpreterLoop)
        {
            var controlFlowFields = source
                .Instructions.Where(instruction => instruction.OpCode.Code == Code.Ldsflda)
                .Select(instruction => (instruction.Operand as IField)?.ResolveFieldDef())
                .Where(field => field is { InitialValue.Length: >= 88, HasFieldRVA: true, IsInitOnly: true } && field.DeclaringType.IsExplicitLayout && HasPairedInt32Layout(field.InitialValue))
                .DistinctBy(field => field!.MDToken.Raw)
                .ToArray();
            foreach (var controlFlowField in controlFlowFields)
                if (TryRecoverControlFlowStruct(method, controlFlowField!, out recovered, out reason))
                    return true;
            if (controlFlowFields.Length > 0 && reason.Length > 0)
                return false;
            if (!hasByteReads)
                return false;
            var branches = source.Instructions.Where(item => item.OpCode.Code is Code.Br or Code.Br_S && item.Operand is Instruction).Select(item => item.Operand is Instruction target ? source.Instructions.IndexOf(target) : -1).Where(index => index >= 0).Take(10);
            var byteReads = source.Instructions.Select((item, index) => (item, index)).Where(pair => pair.item.OpCode.Code == Code.Ldind_I1).Select(pair => pair.index).Take(10);
            reason = $"interpreter loop was not recognized (branches: {string.Join(',', branches)}; byte reads: {string.Join(',', byteReads)})";
            return false;
        }

        var codeFields = source
            .Instructions.Where(instruction => instruction.OpCode.Code == Code.Ldsflda)
            .Select(instruction => (instruction.Operand as IField)?.ResolveFieldDef())
            .Where(field => field is { InitialValue.Length: > 0, HasFieldRVA: true, IsInitOnly: true })
            .DistinctBy(field => field!.MDToken.Raw)
            .OrderByDescending(field => field!.DeclaringType.IsExplicitLayout)
            .ThenByDescending(field => field!.InitialValue.Length)
            .ToArray();
        if (codeFields.Length == 0)
            return false;
        if (!TryReadHandlers(method, opcodeLocal, loopHeader, out var handlers, out var streamCursor, out var handlerReason))
        {
            reason = handlerReason;
            return false;
        }
        List<VmInstruction>? decoded = null;
        FieldDef? selectedCodeField = null;
        var initialOffset = 0;
        var decodeFailures = new List<string>();
        foreach (var candidate in codeFields)
        {
            var candidateOffset = TryFindInitialBytecodeOffset(source, candidate!, streamCursor, loopHeader);
            if (TryDecode(candidate!.InitialValue, handlers, method, candidateOffset, out decoded, out var decodeReason))
            {
                selectedCodeField = candidate;
                initialOffset = candidateOffset;
                break;
            }
            var preview = Convert.ToHexString(candidate.InitialValue.AsSpan(0, Math.Min(16, candidate.InitialValue.Length)));
            decodeFailures.Add($"{candidate.FullName}[{candidate.InitialValue.Length}]@{candidateOffset}: {decodeReason} (bytes {preview})");
        }
        if (decoded is null || selectedCodeField is null)
        {
            reason = $"no referenced data field decoded as a complete VM method ({string.Join(" | ", decodeFailures)}; cursor setup: {DescribeCursorSetup(source, streamCursor, loopHeader)})";
            return false;
        }
        TryFoldCharArrayString(decoded);
        RemoveUnusedVirtualInitializers(decoded);
        NormalizeVirtualFallthroughs(decoded);

        var output = new CilBody { InitLocals = true, MaxStack = Math.Max(source.MaxStack, (ushort)8) };
        foreach (var instruction in source.Instructions.TakeWhile(instruction => instruction.OpCode.Code is Code.Nop or Code.Call or Code.Callvirt))
            output.Instructions.Add(new Instruction(instruction.OpCode, instruction.Operand));
        var intLocals = CreateVirtualLocals(method, source, output, typeof(int));
        var sbyteLocals = CreateVirtualLocals(method, source, output, typeof(sbyte));
        var objectLocals = CreateVirtualLocals(method, source, output, typeof(object));
        var doubleLocals = CreateVirtualLocals(method, source, output, typeof(double));
        if (!Emit(method, decoded, intLocals, sbyteLocals, objectLocals, doubleLocals, output, out var emitReason))
        {
            var lastOffset = decoded.Count == 0 ? "<none>" : decoded[^1].Offset.ToString();
            var stringCount = decoded.Count(item => item.StringValue is not null);
            reason = $"{emitReason} (decoded instructions: {decoded.Count}; string literals: {stringCount}; last bytecode offset: {lastOffset})";
            return false;
        }
        RemoveUnreferencedNops(output);
        CompactLocals(output);
        output.OptimizeMacros();
        method.Body = output;
        if (!ControlFlowGraph.TryCreate(method, 0, true, out _, out var stackFailure))
        {
            method.Body = source;
            reason = $"recovered CIL failed stack/control-flow validation: {stackFailure}";
            return false;
        }
        method.Body = source;
        RestoreVirtualizedCatch(method, decoded, output);
        recovered = output;
        reason = string.Join(",", decoded.Select(item => $"{item.Opcode}:{item.Operation}").Distinct());
        return true;
    }

    private static void RestoreVirtualizedCatch(MethodDef method, IReadOnlyList<VmInstruction> decoded, CilBody body)
    {
        var sourceHandlers = method.Body?.ExceptionHandlers;
        if (sourceHandlers is not { Count: 1 } || sourceHandlers[0].HandlerType != ExceptionHandlerType.Catch || sourceHandlers[0].CatchType?.FullName != "System.Exception" || method.MethodSig?.RetType.ElementType != ElementType.I4)
            return;

        var exceptionType = method.Module.CorLibTypes.GetTypeRef("System", "ArgumentOutOfRangeException");
        var vmCalls = decoded.Where(item => item.Operation == Operation.Call).ToArray();
        if (vmCalls.Length != 1 || vmCalls[0].CallTarget?.ResolveMethodDef() is not { } callTarget || !CanThrowExceptionType(callTarget, exceptionType.FullName) || !TryGetZeroFallbackSlot(decoded, vmCalls[0], out _))
            return;

        var callInstruction = body.Instructions.FirstOrDefault(instruction => instruction.OpCode.Code is Code.Call or Code.Callvirt);
        if (callInstruction is null)
            return;
        var callIndex = body.Instructions.IndexOf(callInstruction);
        if (callIndex < 0 || callIndex + 1 >= body.Instructions.Count)
            return;

        var returnInstruction = body.Instructions.LastOrDefault(instruction => instruction.OpCode.Code == Code.Ret);
        var returnIndex = returnInstruction is null ? -1 : body.Instructions.IndexOf(returnInstruction);
        if (returnIndex < 0)
            return;
        var callStart = body.Instructions[Math.Max(0, callIndex - 1)];
        var normalExit = body.Instructions.Skip(callIndex + 1).FirstOrDefault(instruction => instruction.OpCode.Code is Code.Br or Code.Br_S && instruction.Operand is Instruction target && body.Instructions.IndexOf(target) > callIndex);
        if (normalExit?.Operand is not Instruction normalTarget)
            return;
        var tryEndIndex = body.Instructions.IndexOf(normalTarget);
        if (tryEndIndex <= callIndex + 1)
            return;
        normalExit.OpCode = OpCodes.Leave;

        var catchStart = Instruction.Create(OpCodes.Pop);
        var handlerEnd = Instruction.Create(OpCodes.Nop);
        var fallbackReturn = Instruction.Create(OpCodes.Ldc_I4_0);
        body.Instructions.Add(catchStart);
        body.Instructions.Add(Instruction.Create(OpCodes.Leave, fallbackReturn));
        body.Instructions.Add(handlerEnd);
        body.Instructions.Add(fallbackReturn);
        body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        body.ExceptionHandlers.Add(
            new ExceptionHandler(ExceptionHandlerType.Catch)
            {
                CatchType = exceptionType,
                TryStart = callStart,
                TryEnd = body.Instructions[tryEndIndex],
                HandlerStart = catchStart,
                HandlerEnd = handlerEnd,
            }
        );
    }

    private static void NormalizeVirtualFallthroughs(List<VmInstruction> decoded)
    {
        for (var index = 0; index + 1 < decoded.Count; index++)
        {
            var instruction = decoded[index];
            if (instruction.Operation is Operation.Branch or Operation.ConditionalBranch or Operation.EqualBranch or Operation.Switch or Operation.Return or Operation.Throw)
                continue;
            decoded[index] = instruction with { FallthroughOffset = decoded[index + 1].Offset };
        }
    }

    private static bool TryGetZeroFallbackSlot(IReadOnlyList<VmInstruction> decoded, VmInstruction call, out int slot)
    {
        slot = -1;
        var callIndex = -1;
        var returnIndex = -1;
        for (var index = 0; index < decoded.Count; index++)
        {
            if (ReferenceEquals(decoded[index], call))
                callIndex = index;
            if (decoded[index].Operation == Operation.Return)
                returnIndex = index;
        }
        if (callIndex < 0 || callIndex + 1 >= decoded.Count || decoded[callIndex + 1].Operation != Operation.StoreInt || decoded[callIndex + 1].Operands.Length == 0)
            return false;
        slot = decoded[callIndex + 1].Operands[0];
        if (returnIndex <= 0)
            return false;
        for (var index = returnIndex - 1; index >= 0; index--)
            if (decoded[index].Operation == Operation.LoadInt && decoded[index].Operands.Length > 0)
                return decoded[index].Operands[0] == slot;
        return false;
    }

    private static bool CanThrowExceptionType(MethodDef method, string exceptionType)
    {
        return CanThrowExceptionType(method, exceptionType, new HashSet<MethodDef>());
    }

    private static bool CanThrowExceptionType(MethodDef method, string exceptionType, ISet<MethodDef> visited)
    {
        if (!visited.Add(method) || !method.HasBody)
            return false;
        foreach (var instruction in method.Body!.Instructions)
        {
            if (instruction.OpCode.Code == Code.Calli && instruction.Operand is MethodSig signature && signature.RetType.FullName == exceptionType)
                return true;
            if (instruction.Operand is not IMethod reference)
                continue;
            if (reference.MethodSig?.RetType.FullName == exceptionType || reference.DeclaringType?.FullName == exceptionType)
                return true;
            if (reference.ResolveMethodDef() is not { } target)
                continue;
            if (IsIndexDispatcher(target))
            {
                foreach (var candidate in GetDispatcherCallTargets(target))
                    if (candidate.MethodSig?.RetType.FullName == exceptionType || candidate.DeclaringType.FullName == exceptionType || CanThrowExceptionType(candidate, exceptionType, visited))
                        return true;
            }
            else if (CanThrowExceptionType(target, exceptionType, visited))
                return true;
        }
        return false;
    }

    private static Local[] CreateVirtualLocals(MethodDef method, CilBody source, CilBody output, Type type)
    {
        var candidateArrays = new List<(int Length, int Index)>();
        for (var index = 1; index < source.Instructions.Count; index++)
        {
            var instruction = source.Instructions[index];
            if (instruction.OpCode.Code != Code.Newarr || instruction.Operand is not ITypeDefOrRef arrayElement)
                continue;
            var matches =
                type == typeof(int) ? arrayElement.FullName == "System.Int32"
                : type == typeof(sbyte) ? arrayElement.FullName == "System.SByte"
                : type == typeof(double) ? arrayElement.FullName == "System.Double"
                : arrayElement.FullName == "System.Object";
            if (!matches || !TryGetInt(source.Instructions[index - 1], out var length) || length < 0 || length > 4096)
                continue;
            candidateArrays.Add((length, index));
        }

        int requested;
        if (type == typeof(object))
        {
            var stackCapacities = new Dictionary<int, int>();
            for (var index = 1; index + 1 < source.Instructions.Count; index++)
            {
                var instruction = source.Instructions[index];
                if (instruction.OpCode.Code == Code.Newarr && instruction.Operand is ITypeDefOrRef element && element.FullName is "System.Byte" or "System.Int64" && TryGetInt(source.Instructions[index - 1], out var length))
                    stackCapacities[length] = stackCapacities.GetValueOrDefault(length) + 1;
            }
            var stackCapacity = stackCapacities.OrderByDescending(pair => pair.Value).FirstOrDefault().Key;
            var nonStackArrays = candidateArrays.Where(array => array.Length != stackCapacity).ToArray();
            requested = nonStackArrays.Length > 0 ? nonStackArrays.OrderByDescending(array => array.Length).First().Length : candidateArrays.OrderByDescending(array => array.Length).FirstOrDefault().Length;
        }
        else
            requested = candidateArrays.OrderByDescending(item => item.Length).FirstOrDefault().Length;
        var explicitArguments = method.Parameters.Count - (method.IsStatic ? 0 : 1);
        if (type == typeof(int))
            requested = Math.Max(requested, explicitArguments);
        if (requested == 0)
            return [];

        var locals = new Local[requested];
        for (var index = 0; index < requested; index++)
        {
            locals[index] = new Local(
                type == typeof(int) ? method.Module.CorLibTypes.Int32
                : type == typeof(sbyte) ? method.Module.CorLibTypes.SByte
                : type == typeof(double) ? method.Module.CorLibTypes.Double
                : method.Module.CorLibTypes.Object
            );
            output.Variables.Add(locals[index]);
        }
        return locals;
    }

    private static void RemoveUnreferencedNops(CilBody body)
    {
        var targets = new HashSet<Instruction>();
        foreach (var instruction in body.Instructions)
        {
            if (instruction.Operand is Instruction target)
                targets.Add(target);
            else if (instruction.Operand is IList<Instruction> switchTargets)
                targets.UnionWith(switchTargets);
        }
        for (var index = body.Instructions.Count - 1; index >= 0; index--)
        {
            var instruction = body.Instructions[index];
            if (instruction.OpCode.Code == Code.Nop && !targets.Contains(instruction))
                body.Instructions.RemoveAt(index);
        }
    }

    private static void CompactLocals(CilBody body)
    {
        var used = body.Instructions.Select(instruction => instruction.Operand).OfType<Local>().ToHashSet();
        if (used.Count == body.Variables.Count)
            return;

        var replacements = new Dictionary<Local, Local>();
        var compacted = new List<Local>(used.Count);
        foreach (var local in body.Variables.Where(used.Contains))
        {
            var replacement = new Local(local.Type);
            replacements.Add(local, replacement);
            compacted.Add(replacement);
        }
        foreach (var instruction in body.Instructions)
            if (instruction.Operand is Local local && replacements.TryGetValue(local, out var replacement))
                instruction.Operand = replacement;
        body.Variables.Clear();
        foreach (var local in compacted)
            body.Variables.Add(local);
    }

    private static bool TryGetStackKind(TypeSig type, out StackKind kind)
    {
        while (type is CModOptSig or CModReqdSig or PinnedSig or SentinelSig or ModuleSig)
            type = type.Next!;

        if (type.ElementType is ElementType.ByRef)
        {
            kind = StackKind.ManagedPointer;
            return true;
        }
        if (type.FullName == "System.StringComparison")
        {
            kind = StackKind.Int32;
            return true;
        }
        if (type.ElementType == ElementType.Void)
        {
            kind = default;
            return false;
        }

        switch (type.ElementType)
        {
            case ElementType.Boolean:
            case ElementType.Char:
            case ElementType.I1:
            case ElementType.U1:
            case ElementType.I2:
            case ElementType.U2:
            case ElementType.I4:
            case ElementType.U4:
                kind = StackKind.Int32;
                return true;
            case ElementType.I8:
            case ElementType.U8:
                kind = StackKind.Int64;
                return true;
            case ElementType.R4:
                kind = StackKind.Float32;
                return true;
            case ElementType.R8:
                kind = StackKind.Float64;
                return true;
            case ElementType.I:
            case ElementType.U:
            case ElementType.Ptr:
            case ElementType.FnPtr:
                kind = StackKind.NativeInt;
                return true;
            case ElementType.TypedByRef:
                kind = StackKind.TypedReference;
                return true;
            case ElementType.Var:
            case ElementType.MVar:
                kind = StackKind.ValueType;
                return true;
            case ElementType.GenericInst:
                var genericInstance = type.ToGenericInstSig();
                if (genericInstance?.GenericType.ElementType == ElementType.Class)
                {
                    kind = StackKind.Object;
                    return true;
                }
                if (genericInstance?.GenericType.ElementType == ElementType.ValueType)
                {
                    kind = StackKind.ValueType;
                    return true;
                }
                break;
            case ElementType.ValueType:
            case ElementType.ValueArray:
                break;
            case ElementType.String:
            case ElementType.Object:
            case ElementType.Class:
            case ElementType.Array:
            case ElementType.SZArray:
                kind = StackKind.Object;
                return true;
        }

        var resolvedType = type.ToTypeDefOrRef()?.ResolveTypeDef();
        if (resolvedType?.BaseType?.FullName == "System.Enum")
        {
            var underlyingType = resolvedType.Fields.FirstOrDefault(field => field.Name == "value__")?.FieldSig?.Type;
            if (underlyingType is not null && !ReferenceEquals(underlyingType, type))
                return TryGetStackKind(underlyingType, out kind);
        }
        if (type.ElementType is ElementType.ValueType or ElementType.ValueArray)
        {
            kind = StackKind.ValueType;
            return true;
        }
        if (type.IsValueType)
        {
            kind = StackKind.ValueType;
            return true;
        }
        if (IsReferenceType(type))
        {
            kind = StackKind.Object;
            return true;
        }
        kind = default;
        return false;
    }

    private static bool IsReferenceType(TypeSig type)
    {
        if (type.ElementType is ElementType.String or ElementType.Object or ElementType.Class or ElementType.Array or ElementType.SZArray)
            return true;
        if (type.ToGenericInstSig() is not { } genericInstance)
            return false;
        return genericInstance.GenericType.ElementType == ElementType.Class || (genericInstance.GenericType.ElementType != ElementType.ValueType && !type.IsValueType);
    }

    private static bool TryGetInt(Instruction instruction, out int value)
    {
        value = instruction.OpCode.Code switch
        {
            Code.Ldc_I4_M1 => -1,
            Code.Ldc_I4_0 => 0,
            Code.Ldc_I4_1 => 1,
            Code.Ldc_I4_2 => 2,
            Code.Ldc_I4_3 => 3,
            Code.Ldc_I4_4 => 4,
            Code.Ldc_I4_5 => 5,
            Code.Ldc_I4_6 => 6,
            Code.Ldc_I4_7 => 7,
            Code.Ldc_I4_8 => 8,
            Code.Ldc_I4_S => (sbyte)instruction.Operand!,
            Code.Ldc_I4 => (int)instruction.Operand!,
            _ => 0,
        };
        return instruction.OpCode.Code is Code.Ldc_I4_M1 or Code.Ldc_I4_0 or Code.Ldc_I4_1 or Code.Ldc_I4_2 or Code.Ldc_I4_3 or Code.Ldc_I4_4 or Code.Ldc_I4_5 or Code.Ldc_I4_6 or Code.Ldc_I4_7 or Code.Ldc_I4_8 or Code.Ldc_I4_S or Code.Ldc_I4;
    }

    private static int TryFindInitialBytecodeOffset(CilBody body, FieldDef codeField, Local streamCursor, Instruction loopHeader)
    {
        var loopIndex = body.Instructions.IndexOf(loopHeader);
        if (loopIndex < 0)
            return 0;
        for (var index = 0; index < loopIndex; index++)
        {
            if (body.Instructions[index].OpCode.Code != Code.Ldsflda || body.Instructions[index].Operand is not IField field || field.ResolveFieldDef() is not { } resolvedField || resolvedField.MDToken != codeField.MDToken)
                continue;

            var end = Math.Min(loopIndex, index + 12);
            for (var cursor = index + 1; cursor < end; cursor++)
            {
                if (!TryGetStoredLocal(body.Instructions[cursor], body, out var stored) || !ReferenceEquals(stored, streamCursor))
                    continue;
                int? offset = null;
                for (var read = index + 1; read < cursor; read++)
                    if (body.Instructions[read].OpCode.Code == Code.Add && read > index + 1 && TryGetInt(body.Instructions[read - 1], out var candidate))
                        offset = candidate;
                return offset.GetValueOrDefault();
            }
        }
        return 0;
    }

    private static string DescribeCursorSetup(CilBody body, Local streamCursor, Instruction loopHeader)
    {
        var loopIndex = body.Instructions.IndexOf(loopHeader);
        var pair = FindBytecodeCursorPair(body.Instructions);
        var stores = Enumerable
            .Range(0, Math.Max(0, loopIndex))
            .Where(index => TryGetStoredLocal(body.Instructions[index], body, out var local) && ReferenceEquals(local, streamCursor))
            .Take(4)
            .Select(index =>
                string.Join(
                    '/',
                    body.Instructions.Skip(Math.Max(0, index - 6))
                        .Take(8)
                        .Select(item =>
                            item.OpCode.Code
                            + (
                                item.Operand is Local local ? $"({body.Variables.IndexOf(local)})"
                                : TryGetInt(item, out var value) ? $"({value})"
                                : string.Empty
                            )
                        )
                )
            );
        var pairDescription = pair is { } cursorPair ? $"pair={body.Variables.IndexOf(cursorPair.Base)}:{cursorPair.Base.Type.FullName},{body.Variables.IndexOf(cursorPair.Offset)}:{cursorPair.Offset.Type.FullName}" : "pair=<none>";
        var offsetStores = pair is { } valuePair
            ? Enumerable
                .Range(0, Math.Max(0, loopIndex))
                .Where(index => TryGetStoredLocal(body.Instructions[index], body, out var local) && ReferenceEquals(local, valuePair.Offset))
                .Take(4)
                .Select(index =>
                    string.Join(
                        '/',
                        body.Instructions.Skip(Math.Max(0, index - 4))
                            .Take(6)
                            .Select(item =>
                                item.OpCode.Code
                                + (
                                    item.Operand is Local local ? $"({body.Variables.IndexOf(local)})"
                                    : TryGetInt(item, out var value) ? $"({value})"
                                    : string.Empty
                                )
                            )
                    )
                )
            : [];
        return $"{pairDescription};base={string.Join(';', stores)};offset={string.Join(';', offsetStores)}";
    }

    private static bool TryGetLoadedLocal(Instruction instruction, CilBody body, out Local local)
    {
        if (instruction.Operand is Local operand && instruction.OpCode.Code is Code.Ldloc or Code.Ldloc_S)
        {
            local = operand;
            return true;
        }
        var index = instruction.OpCode.Code switch
        {
            Code.Ldloc_0 => 0,
            Code.Ldloc_1 => 1,
            Code.Ldloc_2 => 2,
            Code.Ldloc_3 => 3,
            _ => -1,
        };
        local = (uint)index < (uint)body.Variables.Count ? body.Variables[index] : null!;
        return local is not null;
    }

    private static bool TryGetStoredLocal(Instruction instruction, CilBody body, out Local local)
    {
        if (instruction.Operand is Local operand && instruction.OpCode.Code is Code.Stloc or Code.Stloc_S)
        {
            local = operand;
            return true;
        }
        var index = instruction.OpCode.Code switch
        {
            Code.Stloc_0 => 0,
            Code.Stloc_1 => 1,
            Code.Stloc_2 => 2,
            Code.Stloc_3 => 3,
            _ => -1,
        };
        local = (uint)index < (uint)body.Variables.Count ? body.Variables[index] : null!;
        return local is not null;
    }

    private static bool TryResolveCallTarget(MethodDef dispatcher, int slot, out IMethod target)
    {
        target = null!;
        if (!dispatcher.IsStatic || !dispatcher.HasBody)
            return false;
        var instructions = dispatcher.Body!.Instructions;
        for (var index = 0; index < instructions.Count; index++)
        {
            if (instructions[index].OpCode.Code != Code.Switch || instructions[index].Operand is not Instruction[] labels || index < 3 || instructions[index - 1].OpCode.Code != Code.Sub || !TryGetInt(instructions[index - 2], out var minimum))
                continue;
            var caseIndex = slot - minimum;
            if ((uint)caseIndex >= (uint)labels.Length)
                return false;
            var start = instructions.IndexOf(labels[caseIndex]);
            if (start < 0)
                return false;
            for (var cursor = start; cursor < instructions.Count; cursor++)
            {
                var candidate = instructions[cursor];
                if (candidate.OpCode.Code is Code.Call or Code.Callvirt && candidate.Operand is IMethod method)
                {
                    target = method;
                    return true;
                }
                if (cursor != start && labels.Contains(candidate))
                    break;
            }
            return false;
        }
        return false;
    }

    private static bool IsIndexDispatcher(MethodDef method)
    {
        if (!method.IsStatic || !method.HasBody || method.MethodSig is null || method.MethodSig.Params.Count == 0 || method.MethodSig.Params[^1].ElementType != ElementType.I4)
            return false;
        var instructions = method.Body!.Instructions;
        for (var index = 3; index < instructions.Count; index++)
        {
            if (instructions[index].OpCode.Code != Code.Switch || instructions[index - 1].OpCode.Code != Code.Sub || !TryGetInt(instructions[index - 2], out _) || instructions[index].Operand is not Instruction[] targets)
                continue;
            foreach (var target in targets)
            {
                var start = instructions.IndexOf(target);
                if (start < 0)
                    continue;
                var end = targets.Select(instructions.IndexOf).Where(targetIndex => targetIndex > start).DefaultIfEmpty(instructions.Count).Min();
                if (instructions.Skip(start).Take(end - start).Any(candidate => candidate.OpCode.Code == Code.Call))
                    return true;
            }
        }
        return false;
    }

    private enum Operation
    {
        Unsupported,
        Nop,
        LoadConstant,
        LoadInt64,
        StoreInt64,
        LoadFloat64,
        LoadDouble,
        StoreDouble,
        Duplicate,
        LoadString,
        LoadNull,
        LoadInt,
        StoreInt,
        LoadSByte,
        StoreSByte,
        LoadObject,
        StoreObject,
        StoreField,
        LoadField,
        LoadStaticField,
        LoadStaticFieldAddress,
        LoadUnboxedProperty,
        StoreStaticField,
        LoadFunctionPointer,
        NewArray,
        ConvertInt32,
        ConvertInt64,
        Negate,
        BitwiseNot,
        ArrayLength,
        LoadArrayElement,
        StoreArrayElement,
        LoadElementR8,
        LoadToken,
        LoadElementI4,
        StoreElementI4,
        Pop,
        Throw,
        StoreElementI1,
        StoreElementI2,
        StoreElementRef,
        LoadElementRef,
        LoadIndirectU1,
        Box,
        Add,
        CheckedAdd,
        CheckedAddUnsigned,
        CheckedMultiply,
        CheckedMultiplyUnsigned,
        And,
        Or,
        ShiftLeft,
        ShiftRight,
        ShiftRightUnsigned,
        Xor,
        Subtract,
        CheckedSubtract,
        CheckedSubtractUnsigned,
        Multiply,
        Divide,
        DivideUnsigned,
        Remainder,
        RemainderUnsigned,
        LessThan,
        LessThanUnsigned,
        GreaterThan,
        GreaterThanUnsigned,
        Equal,
        Branch,
        ConditionalBranch,
        EqualBranch,
        Switch,
        Call,
        Return,
    }

    private enum StackKind
    {
        Int32,
        Int64,
        Float32,
        Float64,
        NativeInt,
        ManagedPointer,
        TypedReference,
        ValueType,
        Object,
    }

    private sealed record Handler(byte Opcode, Operation Operation, Instruction[] Body, int OperandCount, int? StackDelta = null);

    private sealed record VmInstruction(int Offset, byte Opcode, Handler Handler, int[] Operands, string? StringValue, IMethod? CallTarget = null, int? AuxiliarySlot = null, int? FallthroughOffset = null, IMethod[]? CallTargetCandidates = null)
    {
        public Operation Operation => Handler.Operation;
    }
}
