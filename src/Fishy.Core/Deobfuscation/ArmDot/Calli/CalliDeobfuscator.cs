using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Fishy.Infrastructure.Api;
using Fishy.Infrastructure.Implementation;
using Fishy.Processing.Api;

namespace Fishy.Deobfuscation.ArmDot.Calli;

[TransformCommand("deobfuscator", "armdot-calli", Order = 10, Aliases = ["armdot"], IncludeInFull = true)]
public sealed class CalliDeobfuscator : ITransform
{
    private const int MaximumDispatcherSpan = 4096;

    public string Name => "Armdot indirect calls";

    public int Apply(ProcessingContext context)
    {
        var tables = ReadFunctionTables(context.Module);
        var dispatchers = new Dictionary<DispatcherKey, MethodDef>();
        var changed = 0;

        var calliMethods = context.Module.GetTypes().SelectMany(type => type.Methods).ToArray();
        var calliProcessed = 0;
        foreach (var method in calliMethods)
        {
            calliProcessed++;
            context.ReportMethodProgress(Name, calliProcessed, calliMethods.Length);

            if (!method.HasBody)
                continue;

            var instructions = method.Body!.Instructions;
            var branchTargets = GetBranchTargets(instructions);
            for (var index = 0; index < instructions.Count; index++)
            {
                if (instructions[index].OpCode.Code != Code.Calli || instructions[index].Operand is not MethodSig callSite || callSite.HasThis)
                    continue;
                if (!TryFindTableLoad(method, index, tables, branchTargets, out var access))
                    continue;

                if (access.ConstantIndex is int fixedIndex && access.Entries.TryGetValue(fixedIndex, out var target) && HasSignature(target, callSite))
                {
                    instructions[index].OpCode = OpCodes.Call;
                    instructions[index].Operand = target;
                    instructions.RemoveAt(access.ElementIndex);
                    instructions.RemoveAt(access.TableIndex);
                    if (access.IndexInstruction is not null)
                        instructions.Remove(access.IndexInstruction);
                    changed++;
                    index = Math.Max(access.TableIndex - 1, -1);
                    continue;
                }

                var key = new DispatcherKey(access.Field, method.DeclaringType, SignatureKey(callSite));
                if (!dispatchers.TryGetValue(key, out var dispatcher))
                {
                    dispatcher = CreateDispatcher(context.Module, method.DeclaringType, callSite, access.Entries);
                    dispatchers.Add(key, dispatcher);
                }

                instructions[index].OpCode = OpCodes.Call;
                instructions[index].Operand = dispatcher;
                instructions.RemoveAt(access.ElementIndex);
                instructions.RemoveAt(access.TableIndex);
                changed++;
                index = Math.Max(access.TableIndex - 1, -1);
            }
        }

        return changed;
    }

    private static bool TryFindTableLoad(MethodDef method, int callIndex, IReadOnlyDictionary<FieldDef, Dictionary<int, MethodDef>> tables, HashSet<Instruction> branchTargets, out TableAccess access)
    {
        access = default;
        var instructions = method.Body!.Instructions;
        if (callIndex == 0 || instructions[callIndex - 1].OpCode.Code != Code.Ldelem_I)
            return false;

        var elementIndex = callIndex - 1;
        var indexInstruction = PreviousNonNop(instructions, elementIndex - 1);
        var constantIndex = indexInstruction >= 0 && TryGetInt(instructions[indexInstruction], out var value) ? value : (int?)null;
        for (var candidateIndex = elementIndex - 1; candidateIndex >= 0; candidateIndex--)
        {
            var candidate = instructions[candidateIndex];
            if (IsControlTransfer(candidate.OpCode.Code))
                return false;
            if (candidate.OpCode.Code != Code.Ldsfld || candidate.Operand is not IField field || field.ResolveFieldDef() is not { } definition || !tables.TryGetValue(definition, out var entries))
                continue;

            if (branchTargets.Contains(candidate) || branchTargets.Contains(instructions[elementIndex]))
                return false;

            var stackDepth = 1;
            var safe = true;
            for (var index = candidateIndex + 1; index < elementIndex; index++)
            {
                var instruction = instructions[index];
                if (ControlFlowGraph.IsBlockTerminator(instruction) || !ControlFlowGraph.TryGetStackDelta(instruction, method, out var pop, out var push) || stackDepth < pop + 1)
                {
                    safe = false;
                    break;
                }
                stackDepth = stackDepth - pop + push;
            }
            if (!safe || stackDepth != 2)
                continue;

            var directConstant = constantIndex is not null && PreviousNonNop(instructions, elementIndex - 1) == indexInstruction && PreviousNonNop(instructions, indexInstruction - 1) == candidateIndex;
            if (Enumerable.Range(candidateIndex, elementIndex - candidateIndex + 1).Any(index => branchTargets.Contains(instructions[index])))
                return false;

            access = new TableAccess(definition, entries, candidateIndex, elementIndex, directConstant ? constantIndex : null, directConstant ? instructions[indexInstruction] : null);
            return entries.Count > 0;
        }

        return false;
    }

    private static Dictionary<FieldDef, Dictionary<int, MethodDef>> ReadFunctionTables(ModuleDef module)
    {
        var result = new Dictionary<FieldDef, Dictionary<int, MethodDef>>();
        var ambiguous = new HashSet<(FieldDef Field, int Index)>();
        foreach (var method in module.GetTypes().SelectMany(type => type.Methods).Where(method => method.HasBody))
        {
            var instructions = method.Body!.Instructions;
            for (var index = 0; index < instructions.Count; index++)
            {
                if (instructions[index].OpCode.Code != Code.Stelem_I)
                    continue;

                var functionIndex = PreviousNonNop(instructions, index - 1);
                var tableIndex = PreviousNonNop(instructions, functionIndex - 1);
                var tableLoadIndex = PreviousNonNop(instructions, tableIndex - 1);
                if (
                    functionIndex < 0
                    || tableIndex < 0
                    || tableLoadIndex < 0
                    || instructions[functionIndex].OpCode.Code != Code.Ldftn
                    || instructions[functionIndex].Operand is not IMethod methodRef
                    || methodRef.ResolveMethodDef() is not { } target
                    || !TryGetInt(instructions[tableIndex], out var slot)
                    || instructions[tableLoadIndex].OpCode.Code != Code.Ldsfld
                    || instructions[tableLoadIndex].Operand is not IField fieldRef
                    || fieldRef.ResolveFieldDef() is not { } field
                )
                    continue;

                if (!result.TryGetValue(field, out var entries))
                    result[field] = entries = [];
                var key = (field, slot);
                if (ambiguous.Contains(key))
                    continue;
                if (entries.TryGetValue(slot, out var prior) && prior != target)
                {
                    entries.Remove(slot);
                    ambiguous.Add(key);
                }
                else
                    entries[slot] = target;
            }
        }

        return result;
    }

    private static MethodDef CreateDispatcher(ModuleDef module, TypeDef declaringType, MethodSig callSite, IReadOnlyDictionary<int, MethodDef> entries)
    {
        var parameters = callSite.Params.ToList();
        parameters.Add(module.CorLibTypes.Int32);
        var dispatcher = new MethodDefUser(
            "__ArmdotIndirectDispatch" + declaringType.Methods.Count,
            MethodSig.CreateStatic(callSite.RetType, parameters.ToArray()),
            MethodImplAttributes.IL | MethodImplAttributes.Managed,
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig
        )
        {
            Body = new CilBody { InitLocals = false },
        };
        declaringType.Methods.Add(dispatcher);

        var body = dispatcher.Body!;
        var minimum = entries.Keys.Min();
        var maximum = entries.Keys.Max();
        var span = (long)maximum - minimum + 1;
        if (span > MaximumDispatcherSpan)
            throw new InvalidOperationException("Function-pointer table index range is too sparse to lower safely.");

        var labels = Enumerable.Range(0, (int)span).Select(_ => Instruction.Create(OpCodes.Nop)).ToArray();
        var invalid = Instruction.Create(OpCodes.Ldstr, "Invalid indirect-call target.");
        var indexParameter = dispatcher.Parameters[^1];
        body.Instructions.Add(Instruction.Create(OpCodes.Ldarg, indexParameter));
        body.Instructions.Add(Instruction.Create(OpCodes.Ldc_I4, minimum));
        body.Instructions.Add(Instruction.Create(OpCodes.Sub));
        body.Instructions.Add(Instruction.Create(OpCodes.Switch, labels));
        body.Instructions.Add(Instruction.Create(OpCodes.Br, invalid));

        for (var offset = 0; offset < labels.Length; offset++)
        {
            var slot = minimum + offset;
            body.Instructions.Add(labels[offset]);
            if (!entries.TryGetValue(slot, out var target) || !HasSignature(target, callSite))
            {
                body.Instructions.Add(Instruction.Create(OpCodes.Br, invalid));
                continue;
            }

            for (var parameter = 0; parameter < callSite.Params.Count; parameter++)
                body.Instructions.Add(Instruction.Create(OpCodes.Ldarg, dispatcher.Parameters[parameter]));
            body.Instructions.Add(Instruction.Create(OpCodes.Call, target));
            body.Instructions.Add(Instruction.Create(OpCodes.Ret));
        }

        var references = new TargetRuntimeReferences(module);
        var exceptionType = references.Type("System", "InvalidProgramException");
        var constructor = references.InstanceMethod(exceptionType, ".ctor", MethodSig.CreateInstance(module.CorLibTypes.Void, module.CorLibTypes.String));
        body.Instructions.Add(invalid);
        body.Instructions.Add(Instruction.Create(OpCodes.Newobj, constructor));
        body.Instructions.Add(Instruction.Create(OpCodes.Throw));
        return dispatcher;
    }

    private static bool HasSignature(MethodDef method, MethodSig callSite)
    {
        var signature = method.MethodSig;
        if (signature is null || signature.RetType.FullName != callSite.RetType.FullName || signature.GenParamCount != callSite.GenParamCount)
            return false;

        var expected = new List<TypeSig>();
        if (method.IsInstanceConstructor || (!method.IsStatic && callSite.HasThis))
            return false;
        if (!method.IsStatic)
            expected.Add(method.DeclaringType.ToTypeSig());
        expected.AddRange(signature.Params);
        if (expected.Count != callSite.Params.Count)
            return false;
        for (var index = 0; index < expected.Count; index++)
            if (expected[index].FullName != callSite.Params[index].FullName)
                return false;
        return signature.CallingConvention == callSite.CallingConvention || !method.IsStatic && callSite.CallingConvention == CallingConvention.Default;
    }

    private static HashSet<Instruction> GetBranchTargets(IList<Instruction> instructions)
    {
        var targets = new HashSet<Instruction>();
        foreach (var instruction in instructions)
        {
            if (instruction.Operand is Instruction target)
                targets.Add(target);
            else if (instruction.Operand is Instruction[] multipleTargets)
                targets.UnionWith(multipleTargets);
        }
        return targets;
    }

    private static int PreviousNonNop(IList<Instruction> instructions, int index)
    {
        while (index >= 0 && instructions[index].OpCode.Code == Code.Nop)
            index--;
        return index;
    }

    private static bool IsControlTransfer(Code code) => code is Code.Br or Code.Br_S or Code.Switch or Code.Ret or Code.Throw or Code.Leave or Code.Leave_S or Code.Calli;

    private static string SignatureKey(MethodSig signature) => $"{signature.CallingConvention}:{signature.HasThis}:{signature.RetType.FullName}({string.Join(",", signature.Params.Select(parameter => parameter.FullName))})";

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

    private readonly record struct DispatcherKey(FieldDef Table, TypeDef DispatcherOwner, string Signature);

    private readonly record struct TableAccess(FieldDef Field, Dictionary<int, MethodDef> Entries, int TableIndex, int ElementIndex, int? ConstantIndex, Instruction? IndexInstruction);
}
