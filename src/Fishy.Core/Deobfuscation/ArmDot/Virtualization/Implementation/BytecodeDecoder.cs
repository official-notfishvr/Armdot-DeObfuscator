using System.Buffers.Binary;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private const int MaximumVirtualSwitchCases = 65_536;

    private static bool TryDecode(byte[] stream, Dictionary<byte, Handler> handlers, MethodDef method, int initialOffset, out List<VmInstruction> decoded, out string reason)
    {
        decoded = [];
        reason = string.Empty;
        var decodedByOffset = new Dictionary<int, VmInstruction>();
        var pendingBlocks = new Queue<int>();
        var scheduledBlocks = new HashSet<int>();
        Schedule(initialOffset);
        while (pendingBlocks.Count > 0)
        {
            var cursor = pendingBlocks.Dequeue();
            var blockStart = cursor;
            while (cursor < stream.Length)
            {
                var offset = cursor;
                if (decodedByOffset.ContainsKey(offset))
                    break;
                var opcode = stream[cursor++];
                if (!handlers.TryGetValue(opcode, out var handler))
                {
                    reason =
                        $"bytecode opcode {opcode} at offset {offset} has no handler in block {blockStart} (recent decoded: {string.Join(';', decodedByOffset.Values.OrderBy(item => item.Offset).TakeLast(12).Select(item => $"{item.Offset}:{item.Opcode}:{item.Operation}({string.Join(',', item.Operands)})"))}; inferred: {string.Join(",", handlers.Values.OrderBy(item => item.Opcode).Select(item => $"{item.Opcode}:{item.Operation}/{item.OperandCount}"))})";
                    return false;
                }
                if (handler.Operation == Operation.LoadString)
                {
                    if (cursor + 12 > stream.Length)
                    {
                        reason = $"string payload header for opcode {opcode} at offset {offset} is truncated";
                        return false;
                    }
                    var key = stream[cursor];
                    var byteLength = BitConverter.ToInt32(stream, cursor + 8);
                    cursor += 12;
                    if (byteLength < 0 || (byteLength & 1) != 0 || cursor + byteLength > stream.Length)
                    {
                        reason = $"string payload for opcode {opcode} at offset {offset} has an invalid length";
                        return false;
                    }
                    var decodedBytes = new byte[byteLength];
                    for (var byteIndex = 0; byteIndex < byteLength; byteIndex++)
                        decodedBytes[byteIndex] = (byte)(stream[cursor + byteIndex] ^ key);
                    cursor += byteLength;
                    var text = Encoding.Unicode.GetString(decodedBytes).TrimEnd('\0');
                    decodedByOffset[offset] = new VmInstruction(offset, opcode, handler, [], text, FallthroughOffset: cursor);
                    continue;
                }
                if (handler.Operation == Operation.Switch)
                {
                    var countOffset = cursor + 4;
                    if (countOffset + 4 > stream.Length)
                    {
                        reason = $"switch table size for opcode {opcode} at offset {offset} is truncated";
                        return false;
                    }
                    var caseCount = BitConverter.ToInt32(stream, countOffset);
                    if (caseCount < 0 || caseCount > MaximumVirtualSwitchCases || cursor > stream.Length - 16 || caseCount > (stream.Length - cursor - 16) / 8)
                    {
                        reason = $"switch table for opcode {opcode} at offset {offset} has invalid case count {caseCount}";
                        return false;
                    }
                    var switchOperands = new int[caseCount + 2];
                    switchOperands[0] = caseCount;
                    var tableStart = cursor + 8;
                    for (var caseIndex = 0; caseIndex <= caseCount; caseIndex++)
                    {
                        var targetOffset = tableStart + 4 + caseIndex * 8;
                        if (targetOffset + 4 > stream.Length)
                        {
                            reason = $"switch {(caseIndex == caseCount ? "default target" : $"target {caseIndex}")} for opcode {opcode} at offset {offset} is truncated";
                            return false;
                        }
                        switchOperands[caseIndex + 1] = BitConverter.ToInt32(stream, targetOffset);
                    }
                    cursor = tableStart + 8 + caseCount * 8;
                    decodedByOffset[offset] = new VmInstruction(offset, opcode, handler, switchOperands, null, FallthroughOffset: cursor);
                    foreach (var target in switchOperands.Skip(1))
                        Schedule(target);
                    break;
                }
                var operands = new int[handler.OperandCount];
                for (var index = 0; index < operands.Length; index++)
                {
                    var operandOffset = cursor + 4;
                    if (operandOffset + 4 > stream.Length)
                    {
                        reason =
                            $"operand for opcode {opcode} at offset {offset} is truncated in block {blockStart} after [{string.Join(';', decodedByOffset.Values.OrderBy(item => item.Offset).TakeLast(12).Select(item => $"{item.Offset}:{item.Opcode}:{item.Operation}({string.Join(',', item.Operands)})"))}]";
                        return false;
                    }
                    operands[index] = BitConverter.ToInt32(stream, operandOffset);
                    cursor += 8;
                }
                if (handler.Operation is Operation.LoadInt64 or Operation.LoadFloat64 && operands.Length == 2)
                {
                    var value = BinaryPrimitives.ReadInt64LittleEndian(stream.AsSpan(offset + 9, 8));
                    operands[0] = unchecked((int)value);
                    operands[1] = unchecked((int)(value >> 32));
                }
                if (opcode == 0 && handler.Operation == Operation.Branch)
                {
                    var absoluteTarget = operands[0];
                    if (absoluteTarget < 0 || absoluteTarget > stream.Length)
                    {
                        var inboundBranches = decodedByOffset
                            .Values.Where(item => item.Operation is Operation.Branch or Operation.ConditionalBranch or Operation.EqualBranch or Operation.Switch)
                            .Where(item => GetBranchTargets(item).Contains(blockStart))
                            .Select(item => $"{item.Offset}->{blockStart}");
                        reason =
                            $"default branch at bytecode offset {offset} in block {blockStart} has absolute target {absoluteTarget} outside the {stream.Length}-byte stream (inbound branches: {string.Join(',', inboundBranches)}; decoded branch edges: {string.Join(',', decodedByOffset.Values.Where(item => item.Operation is Operation.Branch or Operation.ConditionalBranch or Operation.EqualBranch or Operation.Switch).Select(item => $"{item.Offset}->{string.Join('/', item.Operands)}"))}; recent blocks: {string.Join(';', decodedByOffset.Values.OrderBy(item => item.Offset).TakeLast(10).Select(item => $"{item.Offset}:{item.Opcode}/{item.Operation}"))})";
                        return false;
                    }
                }
                decodedByOffset[offset] = new VmInstruction(offset, opcode, handler, operands, null, FallthroughOffset: cursor);
                if (handler.Operation == Operation.Branch)
                {
                    Schedule(operands[0]);
                    break;
                }
                if (handler.Operation is Operation.ConditionalBranch or Operation.EqualBranch)
                {
                    Schedule(operands[0]);
                    Schedule(operands[1]);
                    break;
                }
                if (handler.Operation == Operation.Return)
                    break;
            }
        }
        decoded = decodedByOffset.Values.OrderBy(item => item.Offset).ToList();

        void Schedule(int offset)
        {
            if (offset >= 0 && offset < stream.Length && scheduledBlocks.Add(offset))
                pendingBlocks.Enqueue(offset);
        }
        var terminalOffset = decoded.Count == 0 ? -1 : decoded[^1].Offset;
        int? boxedObjectSlot = null;
        for (var index = 0; index < decoded.Count; index++)
        {
            var item = decoded[index];
            if (item.Operation == Operation.Box && item.Operands.Length > 0)
                boxedObjectSlot = item.Operands[0];
            if (item.Operation == Operation.LoadUnboxedProperty && boxedObjectSlot is { } objectSlot)
                item = item with { AuxiliarySlot = objectSlot };
            if (item.Operands.Length > 0)
            {
                var adjusted = item.Operands.ToArray();
                for (var operandIndex = 0; operandIndex < adjusted.Length; operandIndex++)
                    if (item.Operation is Operation.Branch or Operation.ConditionalBranch or Operation.EqualBranch or Operation.Switch)
                    {
                        if (item.Operation == Operation.Switch && operandIndex == 0)
                            continue;
                        if (decoded.Any(candidate => candidate.Offset == adjusted[operandIndex])) { }
                        else if (adjusted[operandIndex] == terminalOffset + 1)
                            adjusted[operandIndex] = terminalOffset;
                        else if (!decoded.Any(candidate => candidate.Offset == adjusted[operandIndex]) && decoded.Any(candidate => candidate.Offset == adjusted[operandIndex] - 1))
                            adjusted[operandIndex]--;
                    }
                item = item with { Operands = adjusted };
                decoded[index] = item;
            }
            if (item.Operation != Operation.Call)
                continue;
            var targetCalliSignature = item.Handler.Body.Where(instruction => instruction.OpCode.Code == Code.Calli).Select(instruction => instruction.Operand as MethodSig).LastOrDefault(signature => signature is not null);
            if (targetCalliSignature is not null && TryResolveCalliTarget(method.Module, item.Handler.Body, item.Operands.Length > 0 ? item.Operands[0] : null, targetCalliSignature, out var indirectTarget))
            {
                decoded[index] = NormalizeResolvedAddressCall(item with { CallTarget = indirectTarget });
                continue;
            }
            if (item.Operands.Length == 0)
            {
                reason = $"call opcode {item.Opcode} at bytecode offset {item.Offset} has no encoded target and no unique calli target (signature: {targetCalliSignature?.ToString() ?? "<none>"}; handler expects {item.Handler.OperandCount} operand(s))";
                return false;
            }
            var dispatchers = item.Handler.Body.Where(instruction => instruction.OpCode.Code is Code.Call or Code.Callvirt).Select(instruction => (instruction.Operand as IMethod)?.ResolveMethodDef()).OfType<MethodDef>().Where(IsIndexDispatcher).Distinct().ToArray();
            var callDispatchers = dispatchers.Length > 1 ? [dispatchers[^1]] : dispatchers;
            IMethod targetMethod = null!;
            var callCandidates = new List<IMethod>();
            foreach (var dispatcher in callDispatchers)
            {
                if (TryResolveCallTarget(dispatcher, item.Operands[0], out var exactCandidate))
                    callCandidates.Add(exactCandidate);
                else
                    foreach (var candidateSlot in new[] { item.Operands[0] - 1, item.Operands[0] + 1 })
                        if (TryResolveCallTarget(dispatcher, candidateSlot, out var candidate) && !callCandidates.Any(existing => existing.MDToken == candidate.MDToken))
                            callCandidates.Add(candidate);
                if (callCandidates.Count > 0)
                    targetMethod = callCandidates[0];
            }
            var resolved = callCandidates.Count > 0;
            if (!resolved && targetCalliSignature is not null && TryResolveCalliTarget(method.Module, item.Handler.Body, item.Operands[0], targetCalliSignature, out var calliTarget))
            {
                decoded[index] = NormalizeResolvedAddressCall(item with { CallTarget = calliTarget });
                continue;
            }
            if (!resolved)
            {
                reason =
                    dispatchers.Length == 0
                        ? $"call target index {item.Operands[0]} has no structurally recognized dispatcher or function-pointer table (calli signature: {targetCalliSignature?.ToString() ?? "<none>"}; table fields: {string.Join(",", item.Handler.Body.Where(instruction => instruction.OpCode.Code == Code.Ldsfld).Select(instruction => (instruction.Operand as IField)?.FullName ?? "<unresolved>"))})"
                        : $"call target index {item.Operands[0]} could not be resolved from dispatchers {string.Join(", ", callDispatchers.Select(dispatcher => dispatcher.FullName))} or its function-pointer table";
                return false;
            }
            decoded[index] = NormalizeResolvedAddressCall(item with { CallTarget = targetMethod, CallTargetCandidates = callCandidates.ToArray() });
        }
        if (decoded.Count == 0 || !decoded.Any(item => item.Operation == Operation.Return))
        {
            reason = $"bytecode stream has no recognized return opcode (decoded: {string.Join(';', decoded.Select(item => $"{item.Offset}:{item.Opcode}:{item.Operation}({string.Join(',', item.Operands)})"))})";
            return false;
        }
        return true;
    }

    private static VmInstruction NormalizeResolvedAddressCall(VmInstruction item)
    {
        if (item.CallTarget is null || !TryGetDirectAddressTarget(item.CallTarget, out _))
            return item;
        return item with { Handler = item.Handler with { Operation = Operation.LoadStaticFieldAddress } };
    }

    private static IEnumerable<int> GetBranchTargets(VmInstruction item) => item.Operation == Operation.Switch ? item.Operands.Skip(1) : item.Operands;

    private static bool TryResolveCalliTarget(ModuleDef module, IReadOnlyList<Instruction> handler, int? slot, MethodSig expectedSignature, out IMethod target)
    {
        target = null!;
        var pointerTable = handler.Where(instruction => instruction.OpCode.Code == Code.Ldsfld).Select(instruction => instruction.Operand as IField).FirstOrDefault(field => field?.FieldSig?.Type.FullName == "System.IntPtr[]")?.ResolveFieldDef();
        if (pointerTable is null)
            return false;

        var methods = module.GetTypes().SelectMany(type => type.Methods).Where(method => method.HasBody);
        IMethod? oneBasedFallback = null;
        var signatureMatches = new Dictionary<uint, IMethod>();
        foreach (var method in methods)
        {
            var instructions = method.Body!.Instructions;
            for (var index = 0; index < instructions.Count; index++)
            {
                if (instructions[index].OpCode.Code != Code.Ldsfld || instructions[index].Operand is not IField field || !ReferenceEquals(field.ResolveFieldDef(), pointerTable))
                    continue;

                var end = Math.Min(index + 8, instructions.Count);
                for (var cursor = index + 1; cursor < end; cursor++)
                {
                    if (!TryGetInt(instructions[cursor], out var tableIndex))
                        continue;
                    IMethod? function = null;
                    for (var functionIndex = cursor + 1; functionIndex < end; functionIndex++)
                    {
                        if (instructions[functionIndex].OpCode.Code is Code.Stelem_I or Code.Stelem_I4)
                            break;
                        if (instructions[functionIndex].OpCode.Code == Code.Ldftn)
                            function = instructions[functionIndex].Operand as IMethod;
                    }
                    if (function is null)
                        continue;
                    if (slot is { } exactSlot && tableIndex == exactSlot && MatchesSignature(function.MethodSig, expectedSignature))
                    {
                        target = function;
                        return true;
                    }
                    if (slot is { } oneBasedSlot && tableIndex == oneBasedSlot - 1 && MatchesSignature(function.MethodSig, expectedSignature))
                        oneBasedFallback ??= function;
                    if (MatchesSignature(function.MethodSig, expectedSignature))
                        signatureMatches.TryAdd(function.MDToken.Raw, function);
                }
            }
        }
        if (oneBasedFallback is not null)
        {
            target = oneBasedFallback;
            return true;
        }
        if (signatureMatches.Count == 1)
        {
            target = signatureMatches.Values.Single();
            return true;
        }
        return false;
    }

    private static bool MatchesSignature(MethodSig? candidate, MethodSig expected) =>
        candidate is not null
        && candidate.HasThis == expected.HasThis
        && candidate.Params.Count == expected.Params.Count
        && candidate.RetType.FullName == expected.RetType.FullName
        && candidate.Params.Select(parameter => parameter.FullName).SequenceEqual(expected.Params.Select(parameter => parameter.FullName), StringComparer.Ordinal);
}
