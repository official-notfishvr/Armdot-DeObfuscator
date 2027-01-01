using System;
using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnlib.DotNet.Writer;
using Fishy.Processing.Api;

namespace Fishy.Deobfuscation.ArmDot.Inlining;

[TransformCommand("deobfuscator", "armdot-inline", Order = 45, Aliases = ["armdot"], IncludeInFull = true)]
public sealed class HelperInliningDeobfuscator : ITransform
{
    private const int MaximumHelperInstructions = 32;
    private const int MaximumCallerInstructions = 65_536;
    private const int MaximumInlineSitesPerMethod = 256;
    private const int MaximumMethodGrowth = 4_096;
    private const int MaximumDiagnostics = 40;
    private readonly List<string> _diagnostics = [];

    public string Name => "Armdot helper inlining";
    public IReadOnlyList<string> Diagnostics => _diagnostics;

    public int Apply(ProcessingContext context)
    {
        _diagnostics.Clear();
        var module = context.Module;
        var methods = Methods(module).ToArray();
        var candidates = methods.Where(method => IsCandidate(module, method)).ToHashSet();
        if (candidates.Count == 0)
            return 0;

        var recursive = FindRecursiveCandidates(candidates);
        candidates.ExceptWith(recursive);
        if (candidates.Count == 0)
            return 0;

        var inlinedTargets = new HashSet<MethodDef>();
        var inlinedSites = 0;
        var inliningProcessed = 0;
        foreach (var caller in methods)
        {
            inliningProcessed++;
            context.ReportMethodProgress(Name, inliningProcessed, methods.Length);
            if (!caller.HasBody || caller.Body!.Instructions.Count > MaximumCallerInstructions)
                continue;
            if (!caller.Body.Instructions.Any(instruction => IsCandidateCall(caller, instruction, candidates, out _)))
                continue;

            var originalBody = caller.Body;
            var workingBody = CloneBody(originalBody);
            caller.Body = workingBody;
            var callerInlinedSites = 0;
            var originalInstructionCount = workingBody.Instructions.Count;
            var growthLimit = Math.Min(MaximumMethodGrowth, Math.Max(128, originalInstructionCount * 2));

            while (callerInlinedSites < MaximumInlineSitesPerMethod && workingBody.Instructions.Count <= originalInstructionCount + growthLimit)
            {
                var changedThisPass = false;
                var instructions = workingBody.Instructions;
                for (var index = 0; index < instructions.Count; index++)
                {
                    if (!IsCandidateCall(caller, instructions[index], candidates, out var target))
                        continue;
                    if (!TryInlineCall(caller, workingBody, index, target, out var reason))
                    {
                        if (reason.Length > 0)
                            AddDiagnostic($"{caller.FullName}: kept {target.Name}; {reason}");
                        continue;
                    }

                    callerInlinedSites++;
                    inlinedTargets.Add(target);
                    changedThisPass = true;
                    break;
                }

                if (!changedThisPass)
                    break;
            }

            if (callerInlinedSites == 0)
            {
                caller.Body = originalBody;
                continue;
            }

            if (!MaxStackCalculator.GetMaxStack(workingBody.Instructions, workingBody.ExceptionHandlers, out var maxStack) || maxStack > ushort.MaxValue)
            {
                caller.Body = originalBody;
                AddDiagnostic($"{caller.FullName}: inlining rolled back because the resulting body failed max-stack validation");
                continue;
            }

            workingBody.MaxStack = (ushort)maxStack;
            workingBody.KeepOldMaxStack = false;
            inlinedSites += callerInlinedSites;
        }

        var removedHelpers = RemoveUnusedInlinedHelpers(module, inlinedTargets);
        if (inlinedSites > 0 || removedHelpers > 0)
            AddDiagnostic($"inlined {inlinedSites} helper call(s) and removed {removedHelpers} now-unreferenced helper method(s)");

        return inlinedSites + removedHelpers;
    }

    private static bool IsCandidate(ModuleDef module, MethodDef method)
    {
        if (
            method.Module != module
            || method.DeclaringType is null
            || !method.IsPrivate
            || !method.IsStatic
            || method.IsVirtual
            || method.HasOverrides
            || method == module.EntryPoint
            || method.Name.String is ".ctor" or ".cctor"
            || method.IsSpecialName
            || method.IsSynchronized
            || method.HasCustomAttributes
            || method.GenericParameters.Count != 0
            || method.DeclaringType.GenericParameters.Count != 0
            || !method.HasBody
            || method.MethodSig is not { HasThis: false, GenParamCount: 0 }
            || method.Body!.Variables.Count != 0
            || method.Body.ExceptionHandlers.Count != 0
            || method.Body.Instructions.Count is < 1 or > MaximumHelperInstructions
        )
            return false;

        var instructions = method.Body.Instructions;
        if (instructions[^1].OpCode.Code != Code.Ret || instructions.Count(instruction => instruction.OpCode.Code == Code.Ret) != 1)
            return false;

        var argumentUseCounts = new int[method.MethodSig.Params.Count];
        for (var index = 0; index < instructions.Count; index++)
        {
            var instruction = instructions[index];
            if (IsArgumentLoad(instruction, out var parameterIndex))
            {
                if (parameterIndex < 0 || parameterIndex >= argumentUseCounts.Length)
                    return false;
                argumentUseCounts[parameterIndex]++;
                continue;
            }

            if (instruction.OpCode.Code is Code.Ldarga or Code.Ldarga_S or Code.Ldarg or Code.Ldarg_S)
                return false;
            if (instruction.OpCode.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Throw)
                return false;
            if (instruction.OpCode.OpCodeType == OpCodeType.Prefix)
                return false;
            if (instruction.OpCode.Code is Code.Jmp or Code.Calli or Code.Leave or Code.Leave_S or Code.Endfinally or Code.Endfilter)
                return false;
        }

        return argumentUseCounts.All(count => count == 1);
    }

    private static HashSet<MethodDef> FindRecursiveCandidates(HashSet<MethodDef> candidates)
    {
        var edges = candidates.ToDictionary(
            method => method,
            method => method.Body!.Instructions.Select(instruction => instruction.Operand as IMethod).Where(reference => reference is not null).Select(reference => reference!.ResolveMethodDef()).Where(target => target is not null && candidates.Contains(target)).Cast<MethodDef>().Distinct().ToArray()
        );
        var recursive = new HashSet<MethodDef>();
        foreach (var method in candidates)
        foreach (var dependency in edges[method])
            if (CanReach(dependency, method, edges, []))
            {
                recursive.Add(method);
                break;
            }

        return recursive;
    }

    private static bool CanReach(MethodDef current, MethodDef target, Dictionary<MethodDef, MethodDef[]> edges, HashSet<MethodDef> visited)
    {
        if (current == target)
            return true;
        if (!visited.Add(current))
            return false;
        return edges[current].Any(dependency => CanReach(dependency, target, edges, visited));
    }

    private static bool IsCandidateCall(MethodDef caller, Instruction instruction, HashSet<MethodDef> candidates, out MethodDef target)
    {
        target = null!;
        if (
            instruction.OpCode.Code != Code.Call
            || instruction.Operand is not IMethod reference
            || reference is MethodSpec
            || reference.MethodSig is not { HasThis: false, GenParamCount: 0 }
            || reference.ResolveMethodDef() is not { } definition
            || !candidates.Contains(definition)
            || definition.DeclaringType != caller.DeclaringType
            || reference.MethodSig.Params.Count != definition.MethodSig!.Params.Count
            || reference.MethodSig.RetType.FullName != definition.MethodSig.RetType.FullName
        )
            return false;

        target = definition;
        return true;
    }

    private static bool TryInlineCall(MethodDef caller, CilBody body, int callIndex, MethodDef target, out string reason)
    {
        reason = string.Empty;
        var helperInstructions = target.Body!.Instructions;
        var parameterCount = target.MethodSig!.Params.Count;
        var producerStart = callIndex - parameterCount;
        if (producerStart < 0)
        {
            reason = "not enough straight-line argument producers";
            return false;
        }

        for (var index = producerStart; index < callIndex; index++)
        {
            if (!IsPureStackProducer(body.Instructions[index]))
            {
                reason = "arguments are not simple, side-effect-free stack producers";
                return false;
            }
        }

        var removed = new HashSet<Instruction>(body.Instructions.Skip(producerStart).Take(parameterCount + 1));
        if (HasBranchTargetInto(body, removed) || HasExceptionBoundaryOrRegionChange(body, producerStart, callIndex))
        {
            reason = "the call crosses a branch target or exception-region boundary";
            return false;
        }
        if (callIndex > 0 && IsPrefix(body.Instructions[callIndex - 1].OpCode.Code))
        {
            reason = "the call has an IL prefix";
            return false;
        }

        var producers = body.Instructions.Skip(producerStart).Take(parameterCount).Select(instruction => instruction.Clone()).ToArray();
        var replacements = new List<Instruction>(helperInstructions.Count - 1);
        foreach (var helperInstruction in helperInstructions.Take(helperInstructions.Count - 1))
        {
            if (IsArgumentLoad(helperInstruction, out var parameterIndex))
            {
                replacements.Add(producers[parameterIndex]);
                continue;
            }

            if (helperInstruction.OpCode.Code is Code.Ldarg or Code.Ldarg_S or Code.Ldarga or Code.Ldarga_S)
            {
                reason = "the helper uses an unsupported argument form";
                return false;
            }

            replacements.Add(helperInstruction.Clone());
        }

        for (var index = callIndex; index >= producerStart; index--)
            body.Instructions.RemoveAt(index);
        for (var index = 0; index < replacements.Count; index++)
            body.Instructions.Insert(producerStart + index, replacements[index]);

        return true;
    }

    private static bool IsArgumentLoad(Instruction instruction, out int parameterIndex)
    {
        parameterIndex = instruction.OpCode.Code switch
        {
            Code.Ldarg_0 => 0,
            Code.Ldarg_1 => 1,
            Code.Ldarg_2 => 2,
            Code.Ldarg_3 => 3,
            _ => -1,
        };
        if (parameterIndex >= 0)
            return true;

        if (instruction.OpCode.Code is Code.Ldarg or Code.Ldarg_S && instruction.Operand is Parameter parameter)
        {
            parameterIndex = parameter.Index;
            return true;
        }

        return false;
    }

    private static bool IsPureStackProducer(Instruction instruction)
    {
        var code = instruction.OpCode.Code;
        return code
            is Code.Ldarg_0
                or Code.Ldarg_1
                or Code.Ldarg_2
                or Code.Ldarg_3
                or Code.Ldarg
                or Code.Ldarg_S
                or Code.Ldarga
                or Code.Ldarga_S
                or Code.Ldloc_0
                or Code.Ldloc_1
                or Code.Ldloc_2
                or Code.Ldloc_3
                or Code.Ldloc
                or Code.Ldloc_S
                or Code.Ldloca
                or Code.Ldloca_S
                or Code.Ldc_I4_M1
                or Code.Ldc_I4_0
                or Code.Ldc_I4_1
                or Code.Ldc_I4_2
                or Code.Ldc_I4_3
                or Code.Ldc_I4_4
                or Code.Ldc_I4_5
                or Code.Ldc_I4_6
                or Code.Ldc_I4_7
                or Code.Ldc_I4_8
                or Code.Ldc_I4
                or Code.Ldc_I4_S
                or Code.Ldc_I8
                or Code.Ldc_R4
                or Code.Ldc_R8
                or Code.Ldnull
                or Code.Ldstr
                or Code.Ldftn
                or Code.Ldtoken;
    }

    private static bool HasBranchTargetInto(CilBody body, HashSet<Instruction> removed)
    {
        foreach (var instruction in body.Instructions)
        {
            if (instruction.Operand is Instruction target && removed.Contains(target))
                return true;
            if (instruction.Operand is Instruction[] targets && targets.Any(removed.Contains))
                return true;
        }

        return false;
    }

    private static bool HasExceptionBoundaryOrRegionChange(CilBody body, int start, int end)
    {
        var instructions = body.Instructions;
        foreach (var handler in body.ExceptionHandlers)
        {
            if (BoundaryInside(handler.TryStart) || BoundaryInside(handler.TryEnd) || BoundaryInside(handler.HandlerStart) || BoundaryInside(handler.HandlerEnd) || BoundaryInside(handler.FilterStart))
                return true;

            var firstInTry = IsWithin(start, handler.TryStart, handler.TryEnd);
            var firstInHandler = IsWithin(start, handler.HandlerStart, handler.HandlerEnd);
            var firstInFilter = handler.FilterStart is not null && IndexOf(handler.FilterStart) >= 0 && start >= IndexOf(handler.FilterStart) && start < IndexOf(handler.HandlerStart);
            for (var index = start + 1; index <= end; index++)
            {
                if (
                    IsWithin(index, handler.TryStart, handler.TryEnd) != firstInTry
                    || IsWithin(index, handler.HandlerStart, handler.HandlerEnd) != firstInHandler
                    || (handler.FilterStart is not null && IndexOf(handler.FilterStart) >= 0 && index >= IndexOf(handler.FilterStart) && index < IndexOf(handler.HandlerStart)) != firstInFilter
                )
                    return true;
            }
        }

        return false;

        bool BoundaryInside(Instruction? boundary)
        {
            if (boundary is null)
                return false;
            var index = IndexOf(boundary);
            return index >= start && index <= end;
        }

        bool IsWithin(int instructionIndex, Instruction? regionStart, Instruction? regionEnd)
        {
            var regionStartIndex = regionStart is null ? 0 : IndexOf(regionStart);
            var regionEndIndex = regionEnd is null ? instructions.Count : IndexOf(regionEnd);
            return regionStartIndex >= 0 && regionEndIndex >= 0 && instructionIndex >= regionStartIndex && instructionIndex < regionEndIndex;
        }

        int IndexOf(Instruction? instruction) => instruction is null ? -1 : instructions.IndexOf(instruction);
    }

    private static bool IsPrefix(Code code) => code is Code.Tailcall or Code.Constrained or Code.Readonly or Code.Volatile or Code.Unaligned or Code.No;

    private static CilBody CloneBody(CilBody source)
    {
        var clone = new CilBody
        {
            InitLocals = source.InitLocals,
            MaxStack = source.MaxStack,
            KeepOldMaxStack = source.KeepOldMaxStack,
        };
        var locals = new Dictionary<Local, Local>();
        foreach (var local in source.Variables)
        {
            var copied = new Local(local.Type);
            clone.Variables.Add(copied);
            locals[local] = copied;
        }

        var instructions = new Dictionary<Instruction, Instruction>();
        foreach (var instruction in source.Instructions)
        {
            var copied = instruction.Clone();
            clone.Instructions.Add(copied);
            instructions[instruction] = copied;
        }

        foreach (var instruction in source.Instructions)
        {
            var copied = instructions[instruction];
            if (instruction.Operand is Local local)
                copied.Operand = locals[local];
            else if (instruction.Operand is Instruction target)
                copied.Operand = instructions[target];
            else if (instruction.Operand is Instruction[] targets)
                copied.Operand = targets.Select(target => instructions[target]).ToArray();
        }

        foreach (var handler in source.ExceptionHandlers)
            clone.ExceptionHandlers.Add(
                new ExceptionHandler(handler.HandlerType)
                {
                    CatchType = handler.CatchType,
                    TryStart = Map(handler.TryStart),
                    TryEnd = Map(handler.TryEnd),
                    HandlerStart = Map(handler.HandlerStart),
                    HandlerEnd = Map(handler.HandlerEnd),
                    FilterStart = Map(handler.FilterStart),
                }
            );

        return clone;

        Instruction? Map(Instruction? instruction) => instruction is null ? null : instructions[instruction];
    }

    private static int RemoveUnusedInlinedHelpers(ModuleDef module, HashSet<MethodDef> candidates)
    {
        var removed = 0;
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var method in candidates.ToArray())
            {
                if (method.DeclaringType is null || method == module.EntryPoint || !method.IsPrivate || !method.IsStatic || method.IsVirtual || method.HasOverrides || method.IsSpecialName || method.HasCustomAttributes || method.Name.String is ".ctor" or ".cctor" || IsReferenced(module, method))
                    continue;

                method.DeclaringType.Methods.Remove(method);
                candidates.Remove(method);
                removed++;
                changed = true;
            }
        }

        return removed;
    }

    private static bool IsReferenced(ModuleDef module, MethodDef target)
    {
        if (module.EntryPoint == target)
            return true;

        foreach (var method in Methods(module))
        {
            if (method == target)
                continue;
            if (method.Overrides.Any(overrideInfo => overrideInfo.MethodBody?.ResolveMethodDef() == target || overrideInfo.MethodDeclaration?.ResolveMethodDef() == target))
                return true;
            if (method.HasBody && method.Body!.Instructions.Any(instruction => instruction.Operand is IMethod called && called.ResolveMethodDef() == target))
                return true;
        }

        return false;
    }

    private static IEnumerable<MethodDef> Methods(ModuleDef module) => module.GetTypes().SelectMany(type => type.Methods);

    private void AddDiagnostic(string diagnostic)
    {
        if (_diagnostics.Count < MaximumDiagnostics)
            _diagnostics.Add(diagnostic);
    }
}
