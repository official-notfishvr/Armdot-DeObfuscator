using System.Collections.Generic;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Fishy.Infrastructure.Implementation;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private const int MaximumFiniteIntegerValues = 2_048;
    private const int MaximumStateMachineAnalysisInstructions = 65_536;

    internal int SimplifyProvenControlFlow(MethodDef method, out string reason)
    {
        reason = string.Empty;
        var source = method.Body;
        if (source is null || !source.InitLocals || !source.Instructions.Any(instruction => instruction.OpCode.Code == Code.Switch))
            return 0;
        if (source.Instructions.Count > MaximumStateMachineAnalysisInstructions)
        {
            reason = $"state-machine simplification skipped by analysis budget ({source.Instructions.Count} instructions; limit {MaximumStateMachineAnalysisInstructions})";
            return 0;
        }

        var working = RewriteArrayBackedStateSwitches(source, out var arraySwitchChanges);
        if (arraySwitchChanges > 0)
        {
            method.Body = working;
            if (!Fishy.Deobfuscation.ArmDot.ControlFlow.ControlFlowDeobfuscator.HasValidStackDepths(method, out _, out var arraySwitchFailure))
            {
                method.Body = source;
                working = source;
                arraySwitchChanges = 0;
                reason = $"array-backed state switch rewrite reverted: {arraySwitchFailure}";
            }
        }
        var controlFlowField = source.Instructions.Where(instruction => instruction.OpCode.Code == Code.Ldsflda).Select(instruction => (instruction.Operand as IField)?.ResolveFieldDef()).FirstOrDefault(field => field is { InitialValue.Length: >= 4, HasFieldRVA: true, IsInitOnly: true });
        var resolvedStaticReads = 0;
        var staticPointerLoads = 0;
        var analyzedBranchFacts = 0;
        var switchSummary = string.Empty;
        var changed = arraySwitchChanges;
        var triedMultiStateFallback = false;
        var maximumStatesPerInstruction = controlFlowField is not null && HasObjectArrayFrame(working) ? 2 : 1;
        for (var round = 0; round < 8; round++)
        {
            method.Body = working;
            if (!ControlFlowStructAnalysis.TryAnalyze(method, controlFlowField, out _, out var branches, out var pointerLoads, out var resolvedReads, out var reachable, out var dispatches, out var analysisFailure, trackArrays: true, maximumStatesPerInstruction: maximumStatesPerInstruction))
            {
                if (source.Instructions.Count > 8_192)
                    reason = $"state-machine analysis stopped: {analysisFailure}";
                break;
            }
            resolvedStaticReads = Math.Max(resolvedStaticReads, resolvedReads);
            staticPointerLoads = Math.Max(staticPointerLoads, pointerLoads);
            analyzedBranchFacts = Math.Max(analyzedBranchFacts, branches.Count);
            switchSummary = string.Join(
                "; ",
                working
                    .Instructions.Where(instruction => instruction.OpCode.Code == Code.Switch && branches.TryGetValue(instruction, out _))
                    .Take(8)
                    .Select(instruction =>
                    {
                        var fact = branches[instruction];
                        var values = string.Join(',', fact.SwitchValues.Order().Take(8));
                        var suffix = fact.SwitchValues.Count > 8 ? $",…{fact.SwitchValues.Count}" : string.Empty;
                        return $"IL_{instruction.Offset:X4}=[{values}{suffix}]{(fact.UnknownSwitchValue ? "+?" : string.Empty)}";
                    })
            );
            var folds = branches.Where(pair => pair.Value.IsKnown).ToArray();
            if (folds.Length == 0 && !triedMultiStateFallback && working.Instructions.Count <= 8_192)
            {
                triedMultiStateFallback = true;
                if (
                    ControlFlowStructAnalysis.TryAnalyze(
                        method,
                        controlFlowField,
                        out var multiStateReads,
                        out var multiStateBranches,
                        out var multiStatePointerLoads,
                        out var multiStateResolvedReads,
                        out var multiStateReachable,
                        out var multiStateDispatches,
                        out _,
                        trackArrays: true,
                        maximumStatesPerInstruction: 64
                    )
                )
                {
                    var multiStateFolds = multiStateBranches.Where(pair => pair.Value.IsKnown).ToArray();
                    if (multiStateFolds.Length > 0)
                    {
                        branches = multiStateBranches;
                        reachable = multiStateReachable;
                        dispatches = multiStateDispatches;
                        folds = multiStateFolds;
                        resolvedStaticReads = Math.Max(resolvedStaticReads, multiStateResolvedReads);
                        staticPointerLoads = Math.Max(staticPointerLoads, multiStatePointerLoads);
                        analyzedBranchFacts = Math.Max(analyzedBranchFacts, multiStateBranches.Count);
                        switchSummary = string.Join(
                            "; ",
                            working
                                .Instructions.Where(instruction => instruction.OpCode.Code == Code.Switch && branches.TryGetValue(instruction, out _))
                                .Take(8)
                                .Select(instruction =>
                                {
                                    var fact = branches[instruction];
                                    var values = string.Join(',', fact.SwitchValues.Order().Take(8));
                                    var suffix = fact.SwitchValues.Count > 8 ? $",…{fact.SwitchValues.Count}" : string.Empty;
                                    return $"IL_{instruction.Offset:X4}=[{values}{suffix}]{(fact.UnknownSwitchValue ? "+?" : string.Empty)}";
                                })
                        );
                    }
                }
            }
            if (folds.Length == 0 && reachable.Count == working.Instructions.Count)
            {
                if (source.Instructions.Count > 8_192)
                    reason = $"state-machine analysis found no unreachable instructions ({reachable.Count} reachable)";
                break;
            }

            var nextBody = CloneBody(working, out var instructionMap);
            var insertedInstructions = new HashSet<Instruction>();
            var rewrittenBackedges = 0;
            var folded = 0;
            foreach (var (instruction, fact) in folds)
            {
                var clone = instructionMap[instruction];
                var popCount = ConditionalPopCount(clone.OpCode.Code);
                if (popCount == 0)
                    continue;
                var index = nextBody.Instructions.IndexOf(clone);
                var firstPop = Instruction.Create(OpCodes.Pop);
                RedirectTargets(nextBody.Instructions, clone, firstPop);
                nextBody.Instructions.Insert(index, firstPop);
                insertedInstructions.Add(firstPop);
                for (var pop = 1; pop < popCount; pop++)
                {
                    var popInstruction = Instruction.Create(OpCodes.Pop);
                    nextBody.Instructions.Insert(index + pop, popInstruction);
                    insertedInstructions.Add(popInstruction);
                }

                if (clone.OpCode.Code == Code.Switch)
                {
                    if (fact.SwitchTarget is { } switchTarget)
                    {
                        clone.OpCode = OpCodes.Br;
                        clone.Operand = instructionMap[switchTarget];
                    }
                    else
                    {
                        clone.OpCode = OpCodes.Nop;
                        clone.Operand = null;
                    }
                }
                else if (fact.Taken == true)
                    clone.OpCode = OpCodes.Br;
                else
                {
                    clone.OpCode = OpCodes.Nop;
                    clone.Operand = null;
                }
                folded++;
            }

            rewrittenBackedges += RewriteStateMachineBackedges(nextBody, instructionMap, dispatches, insertedInstructions);

            nextBody.SimplifyBranches();
            nextBody.OptimizeMacros();
            var reachableClones = reachable.Select(instruction => instructionMap[instruction]).ToHashSet();
            reachableClones.UnionWith(insertedInstructions);
            var removed = RemoveUnreachableInstructions(nextBody, reachableClones);
            if (folded == 0 && removed == 0 && rewrittenBackedges == 0)
            {
                if (source.Instructions.Count > 8_192)
                    reason = $"state-machine analysis found no safe edits ({reachable.Count} reachable, {folds.Length} branch facts)";
                break;
            }
            nextBody.SimplifyBranches();
            nextBody.OptimizeMacros();
            method.Body = nextBody;
            if (!Fishy.Deobfuscation.ArmDot.ControlFlow.ControlFlowDeobfuscator.HasValidStackDepths(method, out _, out var stackFailure))
            {
                method.Body = working;
                reason = $"proven state-machine simplification reverted: {stackFailure}";
                break;
            }

            working = nextBody;
            changed += folded + removed + rewrittenBackedges;
        }

        method.Body = changed > 0 ? working : source;
        if (changed > 0)
        {
            var arraySwitchSummary = arraySwitchChanges > 0 ? $", array-backed dispatcher net instruction reduction={arraySwitchChanges}" : string.Empty;
            reason =
                $"folded {changed} proven state-machine operation(s) (static-data reads={resolvedStaticReads}, pointer loads={staticPointerLoads}, branch facts={analyzedBranchFacts}, table={(controlFlowField?.Name.String ?? "<none>")}{arraySwitchSummary}"
                + (switchSummary.Length == 0 ? ")" : $", switch selectors: {switchSummary})");
        }
        return changed;
    }

    private static CilBody RewriteArrayBackedStateSwitches(CilBody source, out int changed)
    {
        changed = 0;
        var instructions = source.Instructions;
        for (var allocation = 1; allocation + 2 < instructions.Count; allocation++)
        {
            if (
                !TryGetInt(instructions[allocation - 1], out var arrayLength)
                || arrayLength < 8
                || instructions[allocation].OpCode.Code != Code.Newarr
                || instructions[allocation].Operand is not ITypeDefOrRef elementType
                || elementType.FullName != "System.Int32"
                || !TryGetStoredLocal(instructions[allocation + 1], source, out var arrayLocal)
                || arrayLocal.Type.FullName != "System.Int32[]"
            )
                continue;

            var stores = new List<(int Index, int Value, int Start)>();
            var cursor = allocation + 2;
            while (cursor + 3 < instructions.Count && LoadsLocal(instructions[cursor], arrayLocal) && TryGetInt(instructions[cursor + 1], out var arrayIndex) && TryGetInt(instructions[cursor + 2], out var arrayValue) && instructions[cursor + 3].OpCode.Code == Code.Stelem_I4)
            {
                stores.Add((arrayIndex, arrayValue, cursor));
                cursor += 4;
            }
            if (stores.Count < 4 || stores.Any(store => store.Index < 0 || store.Index >= arrayLength) || stores.Select(store => store.Index).Distinct().Count() != stores.Count)
                continue;

            var dispatchStart = -1;
            var switchIndex = -1;
            Instruction? defaultTarget = null;
            Local? selectorLocal = null;
            for (var index = cursor; index + 10 < instructions.Count; index++)
            {
                if (
                    !LoadsLocal(instructions[index], arrayLocal)
                    || !TryGetLoadedLocal(instructions[index + 1], source, out var candidateSelector)
                    || !TryGetInt(instructions[index + 2], out var zeroBeforeLoad)
                    || zeroBeforeLoad != 0
                    || instructions[index + 3].OpCode.Code != Code.Add
                    || instructions[index + 4].OpCode.Code != Code.Ldelem_I4
                    || instructions[index + 5].OpCode.Code != Code.Dup
                    || !TryGetInt(instructions[index + 6], out var zeroBeforeBranch)
                    || zeroBeforeBranch != 0
                    || instructions[index + 7].OpCode.Code is not (Code.Beq or Code.Beq_S)
                    || instructions[index + 7].Operand is not Instruction branchDefault
                    || !TryGetInt(instructions[index + 8], out var oneBeforeSubtract)
                    || oneBeforeSubtract != 1
                    || instructions[index + 9].OpCode.Code != Code.Sub
                    || instructions[index + 10].OpCode.Code != Code.Switch
                    || instructions[index + 10].Operand is not Instruction[] targets
                )
                    continue;

                if (targets.Length != stores.Count)
                    continue;
                var minimumIndex = stores.Min(store => store.Index);
                var maximumIndex = stores.Max(store => store.Index);
                var rangeLength = maximumIndex - minimumIndex + 1;
                if (maximumIndex != arrayLength - 1 || rangeLength < stores.Count || rangeLength > 4_096)
                    continue;
                var values = stores.Select(store => store.Value).Order().ToArray();
                if (!values.SequenceEqual(Enumerable.Range(1, targets.Length)))
                    continue;

                var map = stores.ToDictionary(store => store.Index, store => store.Value);
                dispatchStart = index;
                switchIndex = index + 10;
                defaultTarget = branchDefault;
                selectorLocal = candidateSelector;
                break;
            }
            if (dispatchStart < 0 || switchIndex < 0 || selectorLocal is null || defaultTarget is null)
                continue;

            var removedStoreInstructions = stores.SelectMany(store => Enumerable.Range(store.Start, 4)).ToHashSet();
            var replacedDispatchInstructions = Enumerable.Range(dispatchStart, switchIndex - dispatchStart + 1).ToHashSet();
            var protectedInstructions = removedStoreInstructions.Concat(replacedDispatchInstructions).Select(index => instructions[index]).ToHashSet();
            if (HasExternalTarget(source, protectedInstructions, instructions[dispatchStart]) || HasExceptionBoundary(source, protectedInstructions))
                continue;

            var expectedArrayLoads = stores.Select(store => store.Start).Append(dispatchStart).ToHashSet();
            var validArrayUses = true;
            var arrayStoreCount = 0;
            for (var index = 0; index < instructions.Count; index++)
            {
                if (LoadsLocal(instructions[index], arrayLocal) && !expectedArrayLoads.Contains(index))
                    validArrayUses = false;
                if (TryGetStoredLocal(instructions[index], source, out var storedLocal) && ReferenceEquals(storedLocal, arrayLocal))
                {
                    arrayStoreCount++;
                    if (index != allocation + 1)
                        validArrayUses = false;
                }
                if ((instructions[index].OpCode.Code is Code.Ldloca or Code.Ldloca_S) && instructions[index].Operand is Local addressedLocal && ReferenceEquals(addressedLocal, arrayLocal))
                    validArrayUses = false;
            }
            if (!validArrayUses || arrayStoreCount != 1)
                continue;

            var body = CloneBody(source, out var instructionMap);
            var selectorLocalIndex = source.Variables.IndexOf(selectorLocal);
            var arrayLocalIndex = source.Variables.IndexOf(arrayLocal);
            if (selectorLocalIndex < 0 || selectorLocalIndex >= body.Variables.Count || arrayLocalIndex < 0 || arrayLocalIndex >= body.Variables.Count)
                continue;
            var clonedSelector = body.Variables[selectorLocalIndex];
            var clonedArray = body.Variables[arrayLocalIndex];
            var clonedDefault = instructionMap[defaultTarget];
            var oldDispatchStart = instructionMap[instructions[dispatchStart]];
            var clonedTargets = ((Instruction[])instructions[switchIndex].Operand!).Select(target => instructionMap[target]).ToArray();
            var minimum = stores.Min(store => store.Index);
            var mapping = stores.ToDictionary(store => store.Index, store => store.Value);
            var maximum = stores.Max(store => store.Index);
            var missingSlotTarget = Instruction.Create(OpCodes.Ldc_I4_0);
            var mappedTargets = Enumerable.Range(minimum, maximum - minimum + 1).Select(indexInArray => mapping.TryGetValue(indexInArray, out var value) ? clonedTargets[value - 1] : missingSlotTarget).ToArray();
            var replacement = new List<Instruction>
            {
                Instruction.Create(OpCodes.Ldloc, clonedArray),
                Instruction.Create(OpCodes.Ldloc, clonedSelector),
                Instruction.Create(OpCodes.Ldc_I4_0),
                Instruction.Create(OpCodes.Add),
                Instruction.Create(OpCodes.Ldelem_I4),
                Instruction.Create(OpCodes.Pop),
                Instruction.Create(OpCodes.Ldloc, clonedSelector),
                Instruction.Create(OpCodes.Ldc_I4, minimum),
                Instruction.Create(OpCodes.Sub),
                Instruction.Create(OpCodes.Switch, mappedTargets),
                Instruction.Create(OpCodes.Br, missingSlotTarget),
                missingSlotTarget,
                Instruction.Create(OpCodes.Br, clonedDefault),
            };

            RedirectTargets(body.Instructions, oldDispatchStart, replacement[0]);
            var dispatchBodyStart = body.Instructions.IndexOf(oldDispatchStart);
            for (var index = switchIndex; index >= dispatchStart; index--)
                body.Instructions.RemoveAt(dispatchBodyStart);
            for (var index = 0; index < replacement.Count; index++)
                body.Instructions.Insert(dispatchBodyStart + index, replacement[index]);

            foreach (var storeInstructionIndex in removedStoreInstructions.OrderDescending())
                body.Instructions.Remove(instructionMap[instructions[storeInstructionIndex]]);

            body.SimplifyBranches();
            body.OptimizeMacros();
            changed = Math.Max(1, removedStoreInstructions.Count + (switchIndex - dispatchStart + 1) - replacement.Count);
            return body;
        }

        return source;
    }

    private static bool HasExternalTarget(CilBody body, ISet<Instruction> protectedInstructions, Instruction permittedTarget)
    {
        foreach (var instruction in body.Instructions)
        {
            if (instruction.Operand is Instruction target && protectedInstructions.Contains(target) && !ReferenceEquals(target, permittedTarget))
                return true;
            if (instruction.Operand is Instruction[] targets && targets.Any(target => protectedInstructions.Contains(target)))
                return true;
        }
        return false;
    }

    private static bool HasExceptionBoundary(CilBody body, ISet<Instruction> instructions)
    {
        foreach (var handler in body.ExceptionHandlers)
            if (
                handler.TryStart is not null && instructions.Contains(handler.TryStart)
                || handler.TryEnd is not null && instructions.Contains(handler.TryEnd)
                || handler.HandlerStart is not null && instructions.Contains(handler.HandlerStart)
                || handler.HandlerEnd is not null && instructions.Contains(handler.HandlerEnd)
                || handler.FilterStart is not null && instructions.Contains(handler.FilterStart)
            )
                return true;
        return false;
    }

    private static int RewriteStateMachineBackedges(CilBody body, Dictionary<Instruction, Instruction> instructionMap, IReadOnlyList<ControlFlowStructAnalysis.SwitchDispatchInfo> dispatches, ISet<Instruction> insertedInstructions)
    {
        var changed = 0;
        var rewritten = new HashSet<Instruction>();
        var instructionIndexes = body.Instructions.Select((instruction, index) => (instruction, index)).ToDictionary(pair => pair.instruction, pair => pair.index);
        foreach (var dispatch in dispatches)
        {
            if (dispatch.IsAmbiguous || dispatch.StateLocal is not { } stateLocal)
                continue;
            var switchInstruction = instructionMap[dispatch.SwitchInstruction];
            if (switchInstruction.Operand is not Instruction[] clonedTargets)
                continue;
            var switchIndex = instructionIndexes[switchInstruction];
            foreach (var (branch, stateValue) in dispatch.Backedges)
            {
                if (rewritten.Contains(branch) || !stateValue.IsInteger)
                    continue;
                var clone = instructionMap[branch];
                if (clone.OpCode.Code is not (Code.Br or Code.Br_S) || clone.Operand is not Instruction loopTarget || !instructionIndexes.TryGetValue(loopTarget, out var loopTargetIndex) || loopTargetIndex > switchIndex)
                    continue;
                var candidateDispatches = dispatches.Count(candidate => candidate.Backedges.ContainsKey(branch) && candidate.StateLocal is not null);
                if (candidateDispatches != 1)
                    continue;

                var stateValues = stateValue.GetIntegers().Distinct().Order().ToArray();
                if (stateValues.Length is < 1 or > 4 || stateValues.Any(value => value < dispatch.Minimum || (uint)(value - dispatch.Minimum) >= (uint)clonedTargets.Length))
                    continue;
                var firstInsertedIndex = body.Instructions.IndexOf(clone);
                var local = body.Variables[stateLocal.Index];
                var existingStates = GetExistingBackedgeStates(body, firstInsertedIndex, local, dispatch.Minimum, clonedTargets);
                var missingStates = stateValues.Where(value => !existingStates.Contains(value)).ToArray();
                if (missingStates.Length == 0)
                    continue;
                var inserted = new List<Instruction>();
                foreach (var state in missingStates)
                {
                    inserted.Add(Instruction.Create(OpCodes.Ldloc, local));
                    inserted.Add(Instruction.Create(OpCodes.Ldc_I4, state));
                    inserted.Add(Instruction.Create(OpCodes.Beq, clonedTargets[state - dispatch.Minimum]));
                }
                if (existingStates.Count == 0)
                    RedirectTargets(body.Instructions, clone, inserted[0]);
                foreach (var instruction in inserted)
                    insertedInstructions.Add(instruction);
                for (var index = 0; index < inserted.Count; index++)
                    body.Instructions.Insert(firstInsertedIndex + index, inserted[index]);
                rewritten.Add(branch);
                changed += inserted.Count;
            }
        }
        return changed;
    }

    private static HashSet<int> GetExistingBackedgeStates(CilBody body, int branchIndex, Local stateLocal, int minimum, IReadOnlyList<Instruction> switchTargets)
    {
        var existingStates = new HashSet<int>();
        for (var index = branchIndex - 3; index >= 0; index -= 3)
        {
            var load = body.Instructions[index];
            var value = body.Instructions[index + 1];
            var branch = body.Instructions[index + 2];
            if (!LoadsLocal(load, stateLocal) || !TryGetInt(value, out var state) || branch.OpCode.Code is not (Code.Beq or Code.Beq_S) || state < minimum || (uint)(state - minimum) >= (uint)switchTargets.Count || !ReferenceEquals(branch.Operand, switchTargets[state - minimum]))
                break;
            existingStates.Add(state);
        }
        return existingStates;
    }

    private static bool LoadsLocal(Instruction instruction, Local local)
    {
        if (instruction.OpCode.Code is Code.Ldloc or Code.Ldloc_S)
            return ReferenceEquals(instruction.Operand, local);
        return instruction.OpCode.Code switch
        {
            Code.Ldloc_0 => local.Index == 0,
            Code.Ldloc_1 => local.Index == 1,
            Code.Ldloc_2 => local.Index == 2,
            Code.Ldloc_3 => local.Index == 3,
            _ => false,
        };
    }

    private static int RemoveUnreachableInstructions(CilBody body, HashSet<Instruction> reachable)
    {
        if (body.Instructions.Count == 0)
            return 0;

        var instructions = body.Instructions;
        foreach (var handler in body.ExceptionHandlers)
        {
            if (handler.TryStart is not null)
                reachable.Add(handler.TryStart);
            if (handler.TryEnd is not null)
                reachable.Add(handler.TryEnd);
            if (handler.HandlerStart is not null)
                reachable.Add(handler.HandlerStart);
            if (handler.HandlerEnd is not null)
                reachable.Add(handler.HandlerEnd);
            if (handler.FilterStart is not null)
                reachable.Add(handler.FilterStart);
        }
        if (!instructions.Any(reachable.Contains))
            return 0;
        var retained = instructions.Where(reachable.Contains).ToArray();
        var retainedSet = retained.ToHashSet();
        if (retained.Any(instruction => instruction.Operand is Instruction target && !retainedSet.Contains(target)))
            return 0;
        var removed = instructions.Count - retained.Length;
        if (removed == 0)
            return 0;
        var fallback = retained[0];
        foreach (var instruction in retained)
        {
            if (instruction.Operand is not Instruction[] switchTargets)
                continue;
            for (var index = 0; index < switchTargets.Length; index++)
                if (!retainedSet.Contains(switchTargets[index]))
                    switchTargets[index] = fallback;
        }
        instructions.Clear();
        foreach (var instruction in retained)
            instructions.Add(instruction);
        return removed;
    }

    private static bool TryRecoverControlFlowStruct(MethodDef method, FieldDef dataField, out CilBody recovered, out string reason)
    {
        recovered = null!;
        reason = string.Empty;
        var source = method.Body!;
        if (!dataField.DeclaringType.IsExplicitLayout || dataField.InitialValue.Length < 88 || !HasPairedInt32Layout(dataField.InitialValue))
            return false;
        if (source.Instructions.Count > MaximumStateMachineAnalysisInstructions && source.Variables.Count > 1_024)
        {
            reason = $"readonly control-flow struct analysis skipped by analysis budget ({source.Instructions.Count} instructions, {source.Variables.Count} locals)";
            return false;
        }
        var working = source;
        var totalReadFolds = 0;
        var totalBranchFolds = 0;
        var totalRvaReads = 0;
        var totalUnresolvedBranches = 0;
        var totalPointerLoads = 0;
        var totalResolvedReads = 0;
        string? lastFailure = null;

        for (var round = 0; round < 32; round++)
        {
            method.Body = working;
            if (
                !ControlFlowStructAnalysis.TryAnalyze(
                    method,
                    dataField,
                    out var reads,
                    out var branches,
                    out var pointerLoads,
                    out var resolvedReads,
                    out _,
                    out _,
                    out _,
                    trackArrays: true,
                    maximumStatesPerInstruction: HasObjectArrayFrame(source) ? 2
                        : source.Instructions.Count > 8_192 ? 1
                        : 2
                )
            )
            {
                method.Body = source;
                if (totalReadFolds + totalBranchFolds == 0)
                    reason = "readonly control-flow struct analysis did not converge safely";
                break;
            }

            var rvaReads = reads.Where(pair => pair.Value.SawRva).ToArray();
            var readFolds = rvaReads.Where(pair => pair.Value.IsKnown && !pair.Value.SawOther).ToArray();
            var branchFolds = branches.Where(pair => pair.Value.IsKnown).ToArray();
            totalRvaReads = rvaReads.Length;
            totalUnresolvedBranches = branches.Count - branchFolds.Length;
            totalPointerLoads = pointerLoads;
            totalResolvedReads = resolvedReads;
            if (readFolds.Length == 0 && branchFolds.Length == 0)
                break;

            var nextBody = CloneBody(working, out var instructionMap);
            foreach (var (instruction, fact) in readFolds)
            {
                var clone = instructionMap[instruction];
                clone.OpCode = OpCodes.Pop;
                clone.Operand = null;
                nextBody.Instructions.Insert(nextBody.Instructions.IndexOf(clone) + 1, Instruction.Create(OpCodes.Ldc_I4, fact.Value!.Value));
            }
            foreach (var (instruction, fact) in branchFolds)
            {
                var clone = instructionMap[instruction];
                var popCount = ConditionalPopCount(clone.OpCode.Code);
                if (popCount == 0)
                    continue;
                var index = nextBody.Instructions.IndexOf(clone);
                var firstPop = Instruction.Create(OpCodes.Pop);
                RedirectTargets(nextBody.Instructions, clone, firstPop);
                nextBody.Instructions.Insert(index, firstPop);
                for (var pop = 1; pop < popCount; pop++)
                    nextBody.Instructions.Insert(index + pop, Instruction.Create(OpCodes.Pop));
                if (clone.OpCode.Code == Code.Switch)
                {
                    if (fact.SwitchTarget is { } switchTarget)
                    {
                        clone.OpCode = OpCodes.Br;
                        clone.Operand = instructionMap[switchTarget];
                    }
                    else
                    {
                        clone.OpCode = OpCodes.Nop;
                        clone.Operand = null;
                    }
                }
                else if (fact.Taken == true)
                    clone.OpCode = OpCodes.Br;
                else
                {
                    clone.OpCode = OpCodes.Nop;
                    clone.Operand = null;
                }
            }

            nextBody.SimplifyBranches();
            nextBody.OptimizeMacros();
            method.Body = nextBody;
            if (!Fishy.Deobfuscation.ArmDot.ControlFlow.ControlFlowDeobfuscator.HasValidStackDepths(method, out _, out var stackFailure))
            {
                method.Body = source;
                lastFailure = stackFailure;
                break;
            }

            working = nextBody;
            totalReadFolds += readFolds.Length;
            totalBranchFolds += branchFolds.Length;
        }

        method.Body = source;
        if (totalReadFolds + totalBranchFolds == 0)
        {
            reason = lastFailure is null
                ? $"readonly control-flow struct has no independently proven folds (RVA reads={totalRvaReads}, unresolved branches={totalUnresolvedBranches}, pointer loads={totalPointerLoads}, resolved reads={totalResolvedReads})"
                : $"readonly control-flow struct left intact; partial recovery failed stack/control-flow validation: {lastFailure}";
            return false;
        }

        recovered = working;
        reason = $"readonly control-flow records: folded {totalReadFolds} table read(s) and {totalBranchFolds} branch(es); remaining unresolved branches={totalUnresolvedBranches}, RVA reads={totalRvaReads}, pointer loads={totalPointerLoads}, resolved reads={totalResolvedReads}";
        return true;
    }

    private static bool HasPairedInt32Layout(byte[] data)
    {
        if (data.Length % 8 != 0)
            return false;
        var pairs = 0;
        for (var offset = 0; offset < data.Length; offset += 8)
        {
            var first = BitConverter.ToInt32(data, offset);
            var second = BitConverter.ToInt32(data, offset + 4);
            if (ReverseBytes(first) != second)
                return false;
            pairs++;
        }
        return pairs >= 11;
    }

    private static bool HasObjectArrayFrame(CilBody body) =>
        body.Instructions.Any(instruction => instruction.OpCode.Code == Code.Newarr && instruction.Operand is ITypeDefOrRef elementType && elementType.FullName == "System.Object")
        && body.Instructions.Any(instruction => instruction.OpCode.Code == Code.Ldelem_Ref)
        && body.Instructions.Any(instruction => instruction.OpCode.Code == Code.Stelem_Ref);

    private static int ReverseBytes(int value) => (int)(((uint)value >> 24) | (((uint)value >> 8) & 0x0000FF00) | (((uint)value << 8) & 0x00FF0000) | ((uint)value << 24));

    private static CilBody CloneBody(CilBody source, out Dictionary<Instruction, Instruction> instructionMap)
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

        instructionMap = [];
        foreach (var instruction in source.Instructions)
        {
            var copied = instruction.Clone();
            clone.Instructions.Add(copied);
            instructionMap[instruction] = copied;
        }
        var map = instructionMap;
        foreach (var instruction in source.Instructions)
        {
            var copied = instructionMap[instruction];
            if (instruction.Operand is Local local)
                copied.Operand = locals[local];
            else if (instruction.Operand is Instruction target)
                copied.Operand = instructionMap[target];
            else if (instruction.Operand is Instruction[] targets)
                copied.Operand = targets.Select(target => map[target]).ToArray();
        }

        foreach (var handler in source.ExceptionHandlers)
        {
            clone.ExceptionHandlers.Add(
                new ExceptionHandler(handler.HandlerType)
                {
                    CatchType = handler.CatchType,
                    TryStart = handler.TryStart is null ? null : instructionMap[handler.TryStart],
                    TryEnd = handler.TryEnd is null ? null : instructionMap[handler.TryEnd],
                    HandlerStart = handler.HandlerStart is null ? null : instructionMap[handler.HandlerStart],
                    HandlerEnd = handler.HandlerEnd is null ? null : instructionMap[handler.HandlerEnd],
                    FilterStart = handler.FilterStart is null ? null : instructionMap[handler.FilterStart],
                }
            );
        }
        return clone;
    }

    private static void RedirectTargets(IList<Instruction> instructions, Instruction oldTarget, Instruction newTarget)
    {
        foreach (var instruction in instructions)
        {
            if (ReferenceEquals(instruction.Operand, oldTarget))
                instruction.Operand = newTarget;
            else if (instruction.Operand is Instruction[] targets)
                for (var index = 0; index < targets.Length; index++)
                    if (ReferenceEquals(targets[index], oldTarget))
                        targets[index] = newTarget;
        }
    }

    private static int ConditionalPopCount(Code code) =>
        code switch
        {
            Code.Brfalse or Code.Brfalse_S or Code.Brtrue or Code.Brtrue_S or Code.Switch => 1,
            Code.Beq
            or Code.Beq_S
            or Code.Bne_Un
            or Code.Bne_Un_S
            or Code.Bge
            or Code.Bge_S
            or Code.Bge_Un
            or Code.Bge_Un_S
            or Code.Bgt
            or Code.Bgt_S
            or Code.Bgt_Un
            or Code.Bgt_Un_S
            or Code.Ble
            or Code.Ble_S
            or Code.Ble_Un
            or Code.Ble_Un_S
            or Code.Blt
            or Code.Blt_S
            or Code.Blt_Un
            or Code.Blt_Un_S => 2,
            _ => 0,
        };

    private enum ControlFlowValueKind
    {
        Unknown,
        Integer,
        IntegerSet,
        Null,
        String,
        RvaAddress,
        LocalAddress,
        Array,
    }

    private readonly record struct ControlFlowValue(
        ControlFlowValueKind Kind,
        int Integer = 0,
        FieldDef? Field = null,
        int Offset = 0,
        Local? Local = null,
        int ArrayId = -1,
        string? Text = null,
        int Integer2 = 0,
        int Integer3 = 0,
        int Integer4 = 0,
        byte IntegerCount = 1,
        Local? SourceLocal = null,
        Local? LoadedLocal = null,
        IntegerValueSet? ExtendedIntegers = null,
        IntegerValueSet? ExtendedOffsets = null,
        bool ArrayMayBeNull = false
    )
    {
        public static ControlFlowValue Unknown => new(ControlFlowValueKind.Unknown);
        public static ControlFlowValue Null => new(ControlFlowValueKind.Null);
        public bool IsInteger => Kind is ControlFlowValueKind.Integer or ControlFlowValueKind.IntegerSet;

        public IEnumerable<int> GetIntegers()
        {
            if (Kind == ControlFlowValueKind.Integer)
                yield return Integer;
            else if (Kind == ControlFlowValueKind.IntegerSet)
            {
                if (ExtendedIntegers is not null)
                {
                    foreach (var value in ExtendedIntegers.Values)
                        yield return value;
                    yield break;
                }
                yield return Integer;
                if (IntegerCount > 1)
                    yield return Integer2;
                if (IntegerCount > 2)
                    yield return Integer3;
                if (IntegerCount > 3)
                    yield return Integer4;
            }
        }

        public IEnumerable<int> GetArrayIds() => Kind == ControlFlowValueKind.Array && ExtendedIntegers is not null ? ExtendedIntegers.Values : [ArrayId];

        public IEnumerable<int> GetOffsets()
        {
            if (ExtendedOffsets is not null)
            {
                foreach (var value in ExtendedOffsets.Values)
                    yield return value;
                yield break;
            }
            yield return Offset;
        }

        public static ControlFlowValue FromIntegers(IEnumerable<int> integers, Local? sourceLocal = null)
        {
            var values = integers.Distinct().Order().Take(MaximumFiniteIntegerValues + 1).ToArray();
            return values.Length switch
            {
                0 => Unknown,
                1 => new ControlFlowValue(ControlFlowValueKind.Integer, values[0], SourceLocal: sourceLocal),
                2 => new ControlFlowValue(ControlFlowValueKind.IntegerSet, values[0], Integer2: values[1], IntegerCount: 2, SourceLocal: sourceLocal),
                3 => new ControlFlowValue(ControlFlowValueKind.IntegerSet, values[0], Integer2: values[1], Integer3: values[2], IntegerCount: 3, SourceLocal: sourceLocal),
                4 => new ControlFlowValue(ControlFlowValueKind.IntegerSet, values[0], Integer2: values[1], Integer3: values[2], Integer4: values[3], IntegerCount: 4, SourceLocal: sourceLocal),
                <= MaximumFiniteIntegerValues => new ControlFlowValue(ControlFlowValueKind.IntegerSet, values[0], IntegerCount: 0, SourceLocal: sourceLocal, ExtendedIntegers: new IntegerValueSet(values)),
                _ => Unknown,
            };
        }

        public static ControlFlowValue FromOffsets(FieldDef field, IEnumerable<int> offsets)
        {
            var values = offsets.Distinct().Order().Take(MaximumFiniteIntegerValues + 1).ToArray();
            return values.Length switch
            {
                0 => Unknown,
                1 => new ControlFlowValue(ControlFlowValueKind.RvaAddress, Field: field, Offset: values[0]),
                <= MaximumFiniteIntegerValues => new ControlFlowValue(ControlFlowValueKind.RvaAddress, Field: field, Offset: values[0], ExtendedOffsets: new IntegerValueSet(values)),
                _ => Unknown,
            };
        }

        public static ControlFlowValue FromArrayIds(IEnumerable<int> arrayIds, bool mayBeNull = false)
        {
            var values = arrayIds.Distinct().Order().Take(MaximumFiniteIntegerValues + 1).ToArray();
            if (values.Length == 0 || values.Length > MaximumFiniteIntegerValues)
                return Unknown;
            return new ControlFlowValue(ControlFlowValueKind.Array, ArrayId: values[0], IntegerCount: 0, ExtendedIntegers: values.Length == 1 ? null : new IntegerValueSet(values), ArrayMayBeNull: mayBeNull);
        }
    }

    private sealed class IntegerValueSet(int[] values) : IEquatable<IntegerValueSet>
    {
        public int[] Values { get; } = values;

        public bool Equals(IntegerValueSet? other) => other is not null && Values.AsSpan().SequenceEqual(other.Values);

        public override bool Equals(object? obj) => obj is IntegerValueSet other && Equals(other);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            foreach (var value in Values)
                hash.Add(value);
            return hash.ToHashCode();
        }
    }

    private sealed class ReadFact
    {
        public int? Value { get; private set; }
        public HashSet<int> Values { get; } = [];
        public bool Unknown { get; private set; }
        public bool SawRva { get; private set; }
        public bool SawOther { get; private set; }
        public bool IsKnown => Value is not null && !Unknown;

        public void Add(int? value)
        {
            if (value is null)
            {
                Unknown = true;
                return;
            }
            Values.Add(value.Value);
            if (Value is null)
                Value = value;
            else if (Value != value)
                Unknown = true;
        }

        public void MarkRva() => SawRva = true;

        public void MarkOther() => SawOther = true;
    }

    private sealed class BranchFact
    {
        public bool? Taken { get; private set; }
        public bool Unknown { get; private set; }
        public bool HasSwitchTarget { get; private set; }
        public Instruction? SwitchTarget { get; private set; }
        public HashSet<int> SwitchValues { get; } = [];
        public bool UnknownSwitchValue { get; private set; }
        public bool IsKnown => HasSwitchTarget ? !Unknown : Taken is not null && !Unknown;

        public void ObserveSwitchValue(ControlFlowValue value)
        {
            if (!value.IsInteger)
            {
                UnknownSwitchValue = true;
                return;
            }
            SwitchValues.UnionWith(value.GetIntegers());
        }

        public void Add(bool? taken)
        {
            if (taken is null)
            {
                Unknown = true;
                return;
            }
            if (Taken is null)
                Taken = taken;
            else if (Taken != taken)
                Unknown = true;
        }

        public void AddSwitchTarget(Instruction? target)
        {
            if (!HasSwitchTarget)
            {
                HasSwitchTarget = true;
                SwitchTarget = target;
            }
            else if (!ReferenceEquals(SwitchTarget, target))
                Unknown = true;
        }

        public void AddUnknownSwitchTarget()
        {
            HasSwitchTarget = true;
            Unknown = true;
        }
    }

    private sealed class ControlFlowState
    {
        public required ControlFlowValue[] DefaultLocals { get; init; }
        public bool LocalsInitialized { get; init; }
        public Dictionary<int, ControlFlowValue> Locals { get; } = [];
        public List<ControlFlowValue> Stack { get; } = [];
        public Dictionary<int, ControlFlowValue[]> Arrays { get; } = [];

        public ControlFlowValue GetLocal(int index) =>
            Locals.TryGetValue(index, out var value) ? value
            : LocalsInitialized ? DefaultLocals[index]
            : ControlFlowValue.Unknown;

        public void SetLocal(int index, ControlFlowValue value)
        {
            value = value with { LoadedLocal = null };
            var implicitValue = LocalsInitialized ? DefaultLocals[index] : ControlFlowValue.Unknown;
            if (value == implicitValue)
                Locals.Remove(index);
            else
                Locals[index] = value;
        }

        public ControlFlowState Clone()
        {
            var clone = new ControlFlowState { DefaultLocals = DefaultLocals, LocalsInitialized = LocalsInitialized };
            foreach (var pair in Locals)
                clone.Locals[pair.Key] = pair.Value;
            clone.Stack.AddRange(Stack);
            foreach (var pair in Arrays)
                clone.Arrays[pair.Key] = pair.Value;
            return clone;
        }
    }

    private static class ControlFlowStructAnalysis
    {
        private const int MaximumVisitedInstructions = 5_000_000;

        public sealed class SwitchDispatchInfo(Instruction switchInstruction, int minimum)
        {
            public Instruction SwitchInstruction { get; } = switchInstruction;
            public int Minimum { get; } = minimum;
            public Local? StateLocal { get; private set; }
            public bool IsAmbiguous { get; private set; }
            public Dictionary<Instruction, ControlFlowValue> Backedges { get; } = [];

            public void ObserveStateLocal(Local local)
            {
                if (StateLocal is null)
                    StateLocal = local;
                else if (!ReferenceEquals(StateLocal, local))
                    IsAmbiguous = true;
            }

            public void AddBackedge(Instruction instruction, ControlFlowValue value)
            {
                if (Backedges.TryGetValue(instruction, out var prior))
                    Backedges[instruction] = MergeValue(prior, value);
                else
                    Backedges[instruction] = value;
            }
        }

        public static bool TryAnalyze(
            MethodDef method,
            FieldDef? dataField,
            out Dictionary<Instruction, ReadFact> reads,
            out Dictionary<Instruction, BranchFact> branches,
            out int pointerLoads,
            out int resolvedReads,
            out HashSet<Instruction> reachable,
            out List<SwitchDispatchInfo> dispatches,
            out string failureReason,
            bool trackArrays,
            int maximumStatesPerInstruction = 1
        )
        {
            reads = [];
            branches = [];
            reachable = [];
            dispatches = [];
            failureReason = string.Empty;
            pointerLoads = 0;
            resolvedReads = 0;
            var body = method.Body!;
            var instructions = body.Instructions;
            if (instructions.Count == 0)
            {
                failureReason = "method body is empty";
                return false;
            }
            var indexes = instructions.Select((instruction, index) => (instruction, index)).ToDictionary(pair => pair.instruction, pair => pair.index);
            var catchHandlersByInstruction = new List<int>?[instructions.Count];
            var hasObjectArrayFrame = trackArrays && HasObjectArrayFrame(body);
            var hasExplicitControlFlowTable = dataField is { HasFieldRVA: true, IsInitOnly: true } && dataField.DeclaringType.IsExplicitLayout;
            var preciseCatchEdges = hasObjectArrayFrame && hasExplicitControlFlowTable;
            if (preciseCatchEdges)
            {
                foreach (var handler in body.ExceptionHandlers.Where(handler => handler.HandlerType == ExceptionHandlerType.Catch && handler.CatchType?.FullName == "System.Exception"))
                {
                    if (handler.TryStart is null || handler.HandlerStart is null || !indexes.TryGetValue(handler.TryStart, out var tryStart) || !indexes.TryGetValue(handler.HandlerStart, out var handlerStart))
                        continue;
                    var tryEnd = handler.TryEnd is not null && indexes.TryGetValue(handler.TryEnd, out var resolvedTryEnd) ? resolvedTryEnd : instructions.Count;
                    for (var protectedIndex = tryStart; protectedIndex < tryEnd; protectedIndex++)
                        (catchHandlersByInstruction[protectedIndex] ??= []).Add(handlerStart);
                }
            }
            var states = new List<ControlFlowState>?[instructions.Count];
            var processedStates = new int[instructions.Count];
            var widened = new bool[instructions.Count];
            var queued = new bool[instructions.Count];
            var pending = new Queue<int>();
            var defaultLocals = method.Body.Variables.Select(variable => DefaultValue(variable.Type)).ToArray();
            var entry = CreateInitialState(defaultLocals, body.InitLocals);
            var mergeFailure = string.Empty;
            Merge(0, entry);
            foreach (var handler in body.ExceptionHandlers)
            {
                if ((handler.HandlerType != ExceptionHandlerType.Catch || !preciseCatchEdges) && handler.HandlerStart is not null && indexes.TryGetValue(handler.HandlerStart, out var handlerStart))
                {
                    var handlerState = CreateUnknownLocalState(defaultLocals);
                    handlerState.Stack.Add(ControlFlowValue.Unknown);
                    Merge(handlerStart, handlerState);
                }
                if (handler.FilterStart is not null && indexes.TryGetValue(handler.FilterStart, out var filterStart))
                {
                    var filterState = CreateUnknownLocalState(defaultLocals);
                    filterState.Stack.Add(ControlFlowValue.Unknown);
                    Merge(filterStart, filterState);
                }
            }

            var visited = 0;
            while (pending.Count > 0 && visited < MaximumVisitedInstructions)
            {
                var index = pending.Dequeue();
                queued[index] = false;
                var statesAtInstruction = states[index];
                if (statesAtInstruction is null)
                    continue;
                while (processedStates[index] < statesAtInstruction.Count && visited++ < MaximumVisitedInstructions)
                {
                    var state = statesAtInstruction[processedStates[index]++].Clone();
                    var instruction = instructions[index];
                    reachable.Add(instruction);
                    if (MayThrow(instruction.OpCode.Code) && catchHandlersByInstruction[index] is { } catchHandlers)
                    {
                        foreach (var handlerStart in catchHandlers)
                        {
                            var handlerState = state.Clone();
                            handlerState.Stack.Clear();
                            handlerState.Stack.Add(ControlFlowValue.Unknown);
                            Merge(handlerStart, handlerState);
                        }
                    }
                    if (instruction.OpCode.Code == Code.Switch && state.Stack.Count > 0)
                    {
                        var selector = state.Stack[^1];
                        var stateLocal = selector.SourceLocal ?? selector.LoadedLocal;
                        if (stateLocal is not null)
                        {
                            var minimum = index >= 2 && instructions[index - 1].OpCode.Code == Code.Sub && TryGetInt(instructions[index - 2], out var switchMinimum) ? switchMinimum : 0;
                            var dispatch = dispatches.FirstOrDefault(candidate => ReferenceEquals(candidate.SwitchInstruction, instruction));
                            if (dispatch is null)
                                dispatches.Add(dispatch = new SwitchDispatchInfo(instruction, minimum));
                            dispatch.ObserveStateLocal(stateLocal);
                        }
                    }
                    if (instruction.OpCode.Code is Code.Br or Code.Br_S && instruction.Operand is Instruction loopTarget && indexes.TryGetValue(loopTarget, out var targetIndex) && targetIndex < index)
                        foreach (var dispatch in dispatches)
                            if (!dispatch.IsAmbiguous && dispatch.StateLocal is { } local && indexes.TryGetValue(dispatch.SwitchInstruction, out var switchIndex) && targetIndex <= switchIndex && switchIndex < index)
                                dispatch.AddBackedge(instruction, state.GetLocal(local.Index));
                    if (!Execute(method, dataField, instruction, index, indexes, state, reads, branches, trackArrays, ref pointerLoads, ref resolvedReads, out var successors))
                    {
                        failureReason = $"unsupported or invalid stack state at IL_{instruction.Offset:X4} ({instruction.OpCode})";
                        continue;
                    }
                    foreach (var successor in successors)
                        if ((uint)successor.Index < (uint)instructions.Count)
                            Merge(successor.Index, successor.State);
                }
            }
            if (visited >= MaximumVisitedInstructions)
                failureReason = $"analysis visit limit {MaximumVisitedInstructions} was reached";
            if (failureReason.Length == 0)
                failureReason = mergeFailure;
            return failureReason.Length == 0;

            void Enqueue(int index)
            {
                if (queued[index])
                    return;
                queued[index] = true;
                pending.Enqueue(index);
            }

            void Merge(int index, ControlFlowState incoming)
            {
                var currentStates = states[index];
                if (currentStates is null)
                {
                    states[index] = [incoming];
                    Enqueue(index);
                    return;
                }
                if (currentStates.Any(current => current.Stack.Count != incoming.Stack.Count))
                {
                    mergeFailure = $"stack depth mismatch at IL_{instructions[index].Offset:X4}";
                    return;
                }
                if (widened[index])
                {
                    var merged = MergeStates(currentStates[0], incoming);
                    if (!StatesEqual(currentStates[0], merged))
                    {
                        currentStates[0] = merged;
                        Enqueue(index);
                    }
                    return;
                }
                if (currentStates.Any(current => StatesEqual(current, incoming)))
                    return;
                if (currentStates.Count < maximumStatesPerInstruction)
                {
                    currentStates.Add(incoming);
                    Enqueue(index);
                    return;
                }

                var widenedState = incoming;
                foreach (var current in currentStates)
                    widenedState = MergeStates(widenedState, current);
                states[index] = [widenedState];
                processedStates[index] = 0;
                widened[index] = true;
                Enqueue(index);
            }
        }

        private static ControlFlowState CreateInitialState(ControlFlowValue[] defaultLocals, bool initLocals) => new() { DefaultLocals = defaultLocals, LocalsInitialized = initLocals };

        private static ControlFlowState CreateUnknownLocalState(ControlFlowValue[] defaultLocals) => new() { DefaultLocals = defaultLocals, LocalsInitialized = false };

        private static ControlFlowValue DefaultValue(TypeSig type) =>
            type.ElementType is ElementType.Boolean or ElementType.Char or ElementType.I1 or ElementType.U1 or ElementType.I2 or ElementType.U2 or ElementType.I4 or ElementType.U4 ? new ControlFlowValue(ControlFlowValueKind.Integer, 0)
            : type.ElementType is ElementType.String or ElementType.Object or ElementType.Class or ElementType.SZArray or ElementType.Array or ElementType.ByRef ? ControlFlowValue.Null
            : ControlFlowValue.Unknown;

        private static ControlFlowState MergeStates(ControlFlowState left, ControlFlowState right)
        {
            var merged = new ControlFlowState { DefaultLocals = left.DefaultLocals, LocalsInitialized = left.LocalsInitialized && right.LocalsInitialized };
            foreach (var index in left.Locals.Keys.Concat(right.Locals.Keys).Distinct())
                merged.SetLocal(index, MergeValue(left.GetLocal(index), right.GetLocal(index)));
            for (var index = 0; index < left.Stack.Count; index++)
                merged.Stack.Add(MergeValue(left.Stack[index], right.Stack[index]));
            foreach (var pair in left.Arrays)
            {
                if (!right.Arrays.TryGetValue(pair.Key, out var rightArray) || rightArray.Length != pair.Value.Length)
                    merged.Arrays[pair.Key] = pair.Value.ToArray();
                else
                    merged.Arrays[pair.Key] = pair.Value.Select((value, index) => MergeValue(value, rightArray[index])).ToArray();
            }
            foreach (var pair in right.Arrays)
                if (!merged.Arrays.ContainsKey(pair.Key))
                    merged.Arrays[pair.Key] = pair.Value.ToArray();
            return merged;
        }

        private static ControlFlowValue MergeValue(ControlFlowValue left, ControlFlowValue right)
        {
            if (left == right)
                return left;
            if (left.Kind == ControlFlowValueKind.RvaAddress && right.Kind == ControlFlowValueKind.RvaAddress && left.Field?.MDToken == right.Field?.MDToken && left.Field is { } field)
                return ControlFlowValue.FromOffsets(field, left.GetOffsets().Concat(right.GetOffsets()));
            if (left.Kind == ControlFlowValueKind.Array && right.Kind == ControlFlowValueKind.Array)
                return ControlFlowValue.FromArrayIds(left.GetArrayIds().Concat(right.GetArrayIds()), left.ArrayMayBeNull || right.ArrayMayBeNull);
            if (left.Kind == ControlFlowValueKind.Array && right.Kind == ControlFlowValueKind.Null)
                return left with { ArrayMayBeNull = true };
            if (left.Kind == ControlFlowValueKind.Null && right.Kind == ControlFlowValueKind.Array)
                return right with { ArrayMayBeNull = true };
            if (left.IsInteger && right.IsInteger)
            {
                var sourceLocal = left.SourceLocal == right.SourceLocal ? left.SourceLocal : null;
                return ControlFlowValue.FromIntegers(left.GetIntegers().Concat(right.GetIntegers()), sourceLocal);
            }
            return ControlFlowValue.Unknown;
        }

        private static bool StatesEqual(ControlFlowState left, ControlFlowState right)
        {
            if (left.LocalsInitialized != right.LocalsInitialized || left.Locals.Count != right.Locals.Count || !left.Locals.All(pair => right.Locals.TryGetValue(pair.Key, out var value) && value == pair.Value) || !left.Stack.SequenceEqual(right.Stack) || left.Arrays.Count != right.Arrays.Count)
                return false;
            return left.Arrays.All(pair => right.Arrays.TryGetValue(pair.Key, out var array) && pair.Value.SequenceEqual(array));
        }

        private static bool Execute(
            MethodDef method,
            FieldDef? dataField,
            Instruction instruction,
            int index,
            Dictionary<Instruction, int> indexes,
            ControlFlowState state,
            Dictionary<Instruction, ReadFact> reads,
            Dictionary<Instruction, BranchFact> branches,
            bool trackArrays,
            ref int pointerLoads,
            ref int resolvedReads,
            out List<(int Index, ControlFlowState State)> successors
        )
        {
            successors = [];
            var nextStates = successors;
            var code = instruction.OpCode.Code;
            var body = method.Body!;
            var instructions = body.Instructions;
            var next = index + 1;

            if (code is Code.Ldloc or Code.Ldloc_S or Code.Ldloc_0 or Code.Ldloc_1 or Code.Ldloc_2 or Code.Ldloc_3)
            {
                if (!TryGetLoadedLocal(instruction, body, out var local))
                    state.Stack.Add(ControlFlowValue.Unknown);
                else
                {
                    var value = state.GetLocal(local.Index);
                    state.Stack.Add(
                        value.IsInteger ? value with { SourceLocal = value.SourceLocal ?? local, LoadedLocal = local }
                        : value.Kind == ControlFlowValueKind.Array ? value with { LoadedLocal = local }
                        : value
                    );
                }
                return FallThrough();
            }
            if (code is Code.Stloc or Code.Stloc_S or Code.Stloc_0 or Code.Stloc_1 or Code.Stloc_2 or Code.Stloc_3)
            {
                if (!TryPop(state, out var value) || !TryGetStoredLocal(instruction, body, out var local))
                    return false;
                state.SetLocal(local.Index, value);
                return FallThrough();
            }
            if (code is Code.Ldloca or Code.Ldloca_S)
            {
                state.Stack.Add(instruction.Operand is Local local ? new ControlFlowValue(ControlFlowValueKind.LocalAddress, Local: local) : ControlFlowValue.Unknown);
                return FallThrough();
            }
            if (code is Code.Ldarg or Code.Ldarg_S or Code.Ldarg_0 or Code.Ldarg_1 or Code.Ldarg_2 or Code.Ldarg_3 or Code.Ldarga or Code.Ldarga_S)
            {
                state.Stack.Add(ControlFlowValue.Unknown);
                return FallThrough();
            }
            if (code is Code.Starg or Code.Starg_S)
            {
                return TryPop(state, out _) && FallThrough();
            }
            if (TryGetInt(instruction, out var integer))
            {
                state.Stack.Add(new ControlFlowValue(ControlFlowValueKind.Integer, integer));
                return FallThrough();
            }
            if (code == Code.Ldnull)
            {
                state.Stack.Add(ControlFlowValue.Null);
                return FallThrough();
            }
            if (code == Code.Ldstr)
            {
                state.Stack.Add(new ControlFlowValue(ControlFlowValueKind.String, Text: instruction.Operand as string));
                return FallThrough();
            }
            if (dataField is not null && code == Code.Ldsflda && instruction.Operand is IField field && SameField(field, dataField))
            {
                pointerLoads++;
                state.Stack.Add(new ControlFlowValue(ControlFlowValueKind.RvaAddress, Field: dataField));
                return FallThrough();
            }
            if (code == Code.Dup)
            {
                if (state.Stack.Count == 0)
                    return false;
                state.Stack.Add(state.Stack[^1]);
                return FallThrough();
            }
            if (code == Code.Pop)
                return TryPop(state, out _) && FallThrough();
            if (code is Code.Add or Code.Sub or Code.Mul or Code.Div or Code.Div_Un or Code.Rem or Code.Rem_Un or Code.Xor or Code.And or Code.Or or Code.Shl or Code.Shr or Code.Shr_Un)
            {
                if (!TryPop(state, out var right) || !TryPop(state, out var left))
                    return false;
                state.Stack.Add(ApplyBinary(code, left, right));
                return FallThrough();
            }
            if (code is Code.Neg or Code.Not or Code.Conv_I1 or Code.Conv_U1 or Code.Conv_I2 or Code.Conv_U2 or Code.Conv_I4 or Code.Conv_U4 or Code.Conv_I or Code.Conv_U)
            {
                if (!TryPop(state, out var value))
                    return false;
                state.Stack.Add(ApplyUnary(code, value));
                return FallThrough();
            }
            if (code is Code.Ceq or Code.Cgt or Code.Cgt_Un or Code.Clt or Code.Clt_Un)
            {
                if (!TryPop(state, out var right) || !TryPop(state, out var left))
                    return false;
                state.Stack.Add(CompareValue(code, left, right));
                return FallThrough();
            }
            if (code == Code.Newarr)
            {
                if (!TryPop(state, out var lengthValue))
                    return false;
                if (!trackArrays || lengthValue.Kind != ControlFlowValueKind.Integer || lengthValue.Integer < 0 || lengthValue.Integer > 4096)
                    state.Stack.Add(ControlFlowValue.Unknown);
                else
                {
                    var arrayId = index;
                    var defaultElement = instruction.Operand is ITypeDefOrRef elementType ? DefaultValue(elementType.ToTypeSig()) : ControlFlowValue.Unknown;
                    state.Arrays[arrayId] = Enumerable.Repeat(defaultElement, lengthValue.Integer).ToArray();
                    state.Stack.Add(new ControlFlowValue(ControlFlowValueKind.Array, ArrayId: arrayId));
                }
                return FallThrough();
            }
            if (IsLoadElement(code))
            {
                if (!TryPop(state, out var elementIndex) || !TryPop(state, out var array))
                    return false;
                var value = ControlFlowValue.Unknown;
                if (array.Kind == ControlFlowValueKind.Array && elementIndex.IsInteger)
                {
                    var possibleIndexes = elementIndex.GetIntegers().Distinct().ToArray();
                    var candidateArrays = array.GetArrayIds().Where(state.Arrays.ContainsKey).Select(arrayId => state.Arrays[arrayId]).ToArray();
                    if (candidateArrays.Length > 0 && possibleIndexes.Length > 0 && candidateArrays.All(values => possibleIndexes.All(possibleIndex => (uint)possibleIndex < (uint)values.Length)))
                    {
                        value = candidateArrays[0][possibleIndexes[0]];
                        for (var arrayIndex = 0; arrayIndex < candidateArrays.Length; arrayIndex++)
                        for (var possibleIndex = arrayIndex == 0 ? 1 : 0; possibleIndex < possibleIndexes.Length; possibleIndex++)
                            value = MergeValue(value, candidateArrays[arrayIndex][possibleIndexes[possibleIndex]]);
                    }
                }
                state.Stack.Add(value);
                return FallThrough();
            }
            if (IsStoreElement(code))
            {
                if (!TryPop(state, out var value) || !TryPop(state, out var elementIndex) || !TryPop(state, out var array))
                    return false;
                if (array.Kind == ControlFlowValueKind.Array && elementIndex.IsInteger)
                {
                    var possibleIndexes = elementIndex.GetIntegers().Distinct().ToArray();
                    var arrayIds = array.GetArrayIds().Where(state.Arrays.ContainsKey).ToArray();
                    foreach (var arrayId in arrayIds)
                    {
                        var updated = state.Arrays[arrayId].ToArray();
                        var inRangeIndexes = possibleIndexes.Where(possibleIndex => (uint)possibleIndex < (uint)updated.Length).ToArray();
                        if (inRangeIndexes.Length != possibleIndexes.Length)
                            continue;
                        foreach (var possibleIndex in inRangeIndexes)
                            updated[possibleIndex] = arrayIds.Length == 1 && inRangeIndexes.Length == 1 ? value : MergeValue(updated[possibleIndex], value);
                        state.Arrays[arrayId] = updated;
                    }
                }
                return FallThrough();
            }
            if (code is Code.Ldind_I1 or Code.Ldind_U1 or Code.Ldind_I2 or Code.Ldind_U2 or Code.Ldind_I4 or Code.Ldind_U4 or Code.Ldind_I8 or Code.Ldind_I or Code.Ldind_R4 or Code.Ldind_R8 or Code.Ldind_Ref)
            {
                if (!TryPop(state, out var address))
                    return false;
                if (dataField is not null && code == Code.Ldind_I4 && address.Kind == ControlFlowValueKind.RvaAddress && address.Field?.MDToken == dataField.MDToken)
                {
                    resolvedReads++;
                    if (!reads.TryGetValue(instruction, out var fact))
                        reads[instruction] = fact = new ReadFact();
                    fact.MarkRva();
                    if (TryReadRvaInt32(dataField, address, out var loadedValues))
                    {
                        foreach (var loadedValue in loadedValues)
                            fact.Add(loadedValue);
                        state.Stack.Add(ControlFlowValue.FromIntegers(loadedValues));
                    }
                    else
                    {
                        fact.Add(null);
                        state.Stack.Add(ControlFlowValue.Unknown);
                    }
                }
                else if (address.Kind == ControlFlowValueKind.LocalAddress && address.Local is { } local)
                {
                    if (code == Code.Ldind_I4 && !reads.ContainsKey(instruction))
                        reads[instruction] = new ReadFact();
                    reads.GetValueOrDefault(instruction)?.MarkOther();
                    var loaded = state.GetLocal(local.Index);
                    state.Stack.Add(
                        code is Code.Ldind_I1 or Code.Ldind_U1 or Code.Ldind_I2 or Code.Ldind_U2 && loaded.Kind == ControlFlowValueKind.Integer
                            ? loaded with
                            {
                                Integer =
                                    code is Code.Ldind_I1 ? unchecked((sbyte)loaded.Integer)
                                    : code is Code.Ldind_U1 ? (byte)loaded.Integer
                                    : code is Code.Ldind_I2 ? unchecked((short)loaded.Integer)
                                    : (ushort)loaded.Integer,
                            }
                            : loaded
                    );
                }
                else
                {
                    if (dataField is not null && code == Code.Ldind_I4 && !reads.ContainsKey(instruction))
                        reads[instruction] = new ReadFact();
                    if (dataField is not null)
                    {
                        reads.GetValueOrDefault(instruction)?.MarkOther();
                        reads.GetValueOrDefault(instruction)?.Add(null);
                    }
                    state.Stack.Add(ControlFlowValue.Unknown);
                }
                return FallThrough();
            }
            if (code is Code.Stind_I1 or Code.Stind_I2 or Code.Stind_I4 or Code.Stind_I8 or Code.Stind_I or Code.Stind_R4 or Code.Stind_R8 or Code.Stind_Ref)
            {
                if (!TryPop(state, out var value) || !TryPop(state, out var address))
                    return false;
                if (address.Kind == ControlFlowValueKind.LocalAddress && address.Local is { } local)
                    state.SetLocal(local.Index, value);
                return FallThrough();
            }
            if (code == Code.Ldobj)
            {
                if (!TryPop(state, out var address))
                    return false;
                if (dataField is not null && address.Kind == ControlFlowValueKind.RvaAddress && address.Field?.MDToken == dataField.MDToken)
                {
                    if (!reads.TryGetValue(instruction, out var fact))
                        reads[instruction] = fact = new ReadFact();
                    fact.MarkRva();
                    if (TryReadRvaInt32(dataField, address, out var loadedValues))
                    {
                        foreach (var loadedValue in loadedValues)
                            fact.Add(loadedValue);
                        state.Stack.Add(ControlFlowValue.FromIntegers(loadedValues));
                    }
                    else
                    {
                        fact.Add(null);
                        state.Stack.Add(ControlFlowValue.Unknown);
                    }
                }
                else if (address.Kind == ControlFlowValueKind.LocalAddress && address.Local is { } local)
                {
                    reads.GetValueOrDefault(instruction)?.MarkOther();
                    state.Stack.Add(state.GetLocal(local.Index));
                }
                else
                {
                    reads.GetValueOrDefault(instruction)?.MarkOther();
                    state.Stack.Add(ControlFlowValue.Unknown);
                }
                return FallThrough();
            }
            if (code == Code.Stobj)
            {
                if (!TryPop(state, out var value) || !TryPop(state, out var address))
                    return false;
                if (address.Kind == ControlFlowValueKind.LocalAddress && address.Local is { } local)
                    state.SetLocal(local.Index, value);
                return FallThrough();
            }
            if (code == Code.Initobj)
            {
                if (!TryPop(state, out var address))
                    return false;
                if (address.Kind == ControlFlowValueKind.LocalAddress && address.Local is { } local && instruction.Operand is ITypeDefOrRef type)
                    state.SetLocal(local.Index, DefaultValue(type.ToTypeSig()));
                return FallThrough();
            }
            if (code is Code.Box or Code.Unbox_Any or Code.Castclass or Code.Isinst)
            {
                if (!TryPop(state, out var value))
                    return false;
                state.Stack.Add(code is Code.Box or Code.Unbox_Any or Code.Castclass ? value : ControlFlowValue.Unknown);
                return FallThrough();
            }
            if (code == Code.Br || code == Code.Br_S || code == Code.Leave || code == Code.Leave_S)
            {
                if (instruction.Operand is not Instruction target || !indexes.TryGetValue(target, out var targetIndex))
                    return false;
                if (code is Code.Leave or Code.Leave_S)
                    state.Stack.Clear();
                nextStates.Add((targetIndex, state));
                return true;
            }
            if (code == Code.Switch)
            {
                if (!TryPop(state, out var value) || instruction.Operand is not Instruction[] targets)
                    return false;
                AddSwitchValue(instruction, value, branches);
                if (value.IsInteger)
                {
                    foreach (var switchIndex in value.GetIntegers())
                    {
                        if ((uint)switchIndex < (uint)targets.Length)
                        {
                            AddSwitchTarget(instruction, targets[switchIndex], branches);
                            AddTarget(targets[switchIndex], value, switchIndex);
                        }
                        else
                        {
                            AddSwitchTarget(instruction, null, branches);
                            AddNext(value, switchIndex);
                        }
                    }
                }
                else
                {
                    AddUnknownSwitchTarget(instruction, branches);
                    foreach (var target in targets)
                        AddTarget(target);
                    AddNext();
                }
                return true;
            }
            if (IsConditionalBranch(code))
            {
                if (code is Code.Brtrue or Code.Brtrue_S or Code.Brfalse or Code.Brfalse_S && state.Stack.Count > 0 && state.Stack[^1] is { Kind: ControlFlowValueKind.Array, ArrayMayBeNull: true, LoadedLocal: { } arrayLocal } nullableArray)
                {
                    TryPop(state, out _);
                    var branchWhenNonNull = code is Code.Brtrue or Code.Brtrue_S;
                    AddBranchFact(instruction, null, branches);
                    if (instruction.Operand is Instruction arrayTarget && indexes.TryGetValue(arrayTarget, out var arrayTargetIndex))
                    {
                        var targetState = state.Clone();
                        targetState.SetLocal(arrayLocal.Index, nullableArray with { ArrayMayBeNull = false, LoadedLocal = null });
                        nextStates.Add((arrayTargetIndex, branchWhenNonNull ? targetState : SetLocal(targetState, arrayLocal, ControlFlowValue.Null)));
                    }
                    if (next < instructions.Count)
                    {
                        var fallThroughState = state.Clone();
                        fallThroughState.SetLocal(arrayLocal.Index, branchWhenNonNull ? ControlFlowValue.Null : nullableArray with { ArrayMayBeNull = false, LoadedLocal = null });
                        nextStates.Add((next, fallThroughState));
                    }
                    return true;
                }
                if (!EvaluateBranch(code, state, out var taken))
                    return false;
                AddBranchFact(instruction, taken, branches);
                if (taken is true)
                    AddBranchTarget();
                else if (taken is false)
                    AddNext();
                else
                {
                    AddBranchTarget();
                    AddNext();
                }
                return true;
            }
            if (code is Code.Ret or Code.Throw or Code.Rethrow or Code.Endfinally or Code.Endfilter or Code.Jmp)
            {
                if (code == Code.Throw)
                    TryPop(state, out _);
                return true;
            }
            if (code is Code.Ldfld or Code.Ldflda)
            {
                if (!TryPop(state, out _))
                    return false;
                state.Stack.Add(ControlFlowValue.Unknown);
                return FallThrough();
            }
            if (code is Code.Ldsfld)
            {
                state.Stack.Add(ControlFlowValue.Unknown);
                return FallThrough();
            }
            if (code is Code.Stfld)
            {
                return TryPop(state, out _) && TryPop(state, out _) && FallThrough();
            }
            if (code is Code.Stsfld)
                return TryPop(state, out _) && FallThrough();
            if (code is Code.Call or Code.Callvirt or Code.Newobj or Code.Calli)
            {
                if (!ControlFlowGraph.TryGetStackDelta(instruction, method, out var pop, out var push) || state.Stack.Count < pop)
                    return false;
                var arguments = new ControlFlowValue[pop];
                for (var valueIndex = pop - 1; valueIndex >= 0; valueIndex--)
                    TryPop(state, out arguments[valueIndex]);
                foreach (var argument in arguments)
                    if (argument.Kind == ControlFlowValueKind.LocalAddress && argument.Local is { } local)
                        state.SetLocal(local.Index, ControlFlowValue.Unknown);
                for (var valueIndex = 0; valueIndex < push; valueIndex++)
                    state.Stack.Add(ControlFlowValue.Unknown);
                return FallThrough();
            }

            if (!ControlFlowGraph.TryGetStackDelta(instruction, method, out var genericPop, out var genericPush) || state.Stack.Count < genericPop)
                return false;
            for (var count = 0; count < genericPop; count++)
                TryPop(state, out _);
            for (var count = 0; count < genericPush; count++)
                state.Stack.Add(ControlFlowValue.Unknown);
            return FallThrough();

            bool FallThrough()
            {
                if (next >= instructions.Count)
                    return true;
                nextStates.Add((next, state));
                return true;
            }

            void AddNext(ControlFlowValue? selector = null, int? selectorValue = null)
            {
                if (next < instructions.Count)
                    nextStates.Add((next, RefineSelector(state.Clone(), selector, selectorValue)));
            }

            void AddTarget(Instruction target, ControlFlowValue? selector = null, int? selectorValue = null)
            {
                if (indexes.TryGetValue(target, out var targetIndex))
                    nextStates.Add((targetIndex, RefineSelector(state.Clone(), selector, selectorValue)));
            }

            static ControlFlowState RefineSelector(ControlFlowState targetState, ControlFlowValue? selector, int? selectorValue)
            {
                if (selector is not { } value || selectorValue is not int refinedValue)
                    return targetState;
                var refined = new ControlFlowValue(ControlFlowValueKind.Integer, refinedValue);
                if (value.SourceLocal is { } sourceLocal)
                    targetState.SetLocal(sourceLocal.Index, refined);
                if (value.LoadedLocal is { } loadedLocal)
                    targetState.SetLocal(loadedLocal.Index, refined);
                return targetState;
            }

            void AddBranchTarget()
            {
                if (instruction.Operand is Instruction target)
                    AddTarget(target);
            }

            static ControlFlowState SetLocal(ControlFlowState targetState, Local local, ControlFlowValue value)
            {
                targetState.SetLocal(local.Index, value);
                return targetState;
            }
        }

        private static bool TryPop(ControlFlowState state, out ControlFlowValue value)
        {
            value = ControlFlowValue.Unknown;
            if (state.Stack.Count == 0)
                return false;
            value = state.Stack[^1];
            state.Stack.RemoveAt(state.Stack.Count - 1);
            return true;
        }

        private static bool MayThrow(Code code) =>
            code
                is Code.Call
                    or Code.Callvirt
                    or Code.Calli
                    or Code.Newobj
                    or Code.Newarr
                    or Code.Ldfld
                    or Code.Ldflda
                    or Code.Stfld
                    or Code.Ldsfld
                    or Code.Ldsflda
                    or Code.Stsfld
                    or Code.Ldelema
                    or Code.Ldlen
                    or Code.Ldind_I1
                    or Code.Ldind_U1
                    or Code.Ldind_I2
                    or Code.Ldind_U2
                    or Code.Ldind_I4
                    or Code.Ldind_U4
                    or Code.Ldind_I8
                    or Code.Ldind_I
                    or Code.Ldind_R4
                    or Code.Ldind_R8
                    or Code.Ldind_Ref
                    or Code.Stind_I1
                    or Code.Stind_I2
                    or Code.Stind_I4
                    or Code.Stind_I8
                    or Code.Stind_I
                    or Code.Stind_R4
                    or Code.Stind_R8
                    or Code.Stind_Ref
                    or Code.Ldobj
                    or Code.Stobj
                    or Code.Cpobj
                    or Code.Box
                    or Code.Unbox
                    or Code.Unbox_Any
                    or Code.Castclass
                    or Code.Throw
                    or Code.Div
                    or Code.Div_Un
                    or Code.Rem
                    or Code.Rem_Un
                    or Code.Ckfinite
                    or Code.Ldvirtftn
                    or Code.Cpblk
                    or Code.Initblk
            || IsLoadElement(code)
            || IsStoreElement(code);

        private static bool SameField(IField field, FieldDef dataField) => field.ResolveFieldDef()?.MDToken == dataField.MDToken;

        private static bool TryReadRvaInt32(FieldDef dataField, ControlFlowValue address, out int[] values)
        {
            values = [];
            if (address.Kind != ControlFlowValueKind.RvaAddress || address.Field?.MDToken != dataField.MDToken)
                return false;
            var offsets = address.GetOffsets().Distinct().ToArray();
            if (offsets.Length == 0 || offsets.Any(offset => offset < 0 || (long)offset + sizeof(int) > dataField.InitialValue.Length))
                return false;
            values = offsets.Select(offset => BitConverter.ToInt32(dataField.InitialValue, offset)).Distinct().ToArray();
            return values.Length > 0;
        }

        private static ControlFlowValue ApplyBinary(Code code, ControlFlowValue left, ControlFlowValue right)
        {
            if (left.Kind == ControlFlowValueKind.RvaAddress && left.Field is { } leftField && right.IsInteger && (code is Code.Add or Code.Sub))
            {
                var leftOffsets = left.GetOffsets().ToArray();
                var adjustments = right.GetIntegers().ToArray();
                if ((long)leftOffsets.Length * adjustments.Length > 65_536)
                    return ControlFlowValue.Unknown;
                return ControlFlowValue.FromOffsets(leftField, leftOffsets.SelectMany(leftOffset => adjustments.Select(adjustment => code == Code.Add ? unchecked(leftOffset + adjustment) : unchecked(leftOffset - adjustment))));
            }
            if (right.Kind == ControlFlowValueKind.RvaAddress && right.Field is { } rightField && left.IsInteger && code == Code.Add)
            {
                var rightOffsets = right.GetOffsets().ToArray();
                var adjustments = left.GetIntegers().ToArray();
                if ((long)rightOffsets.Length * adjustments.Length > 65_536)
                    return ControlFlowValue.Unknown;
                return ControlFlowValue.FromOffsets(rightField, rightOffsets.SelectMany(rightOffset => adjustments.Select(adjustment => unchecked(rightOffset + adjustment))));
            }
            if (!left.IsInteger || !right.IsInteger)
                return ControlFlowValue.Unknown;

            var leftValues = left.GetIntegers().ToArray();
            var rightValues = right.GetIntegers().ToArray();
            if ((long)leftValues.Length * rightValues.Length > 65_536)
                return ControlFlowValue.Unknown;
            var results = new HashSet<int>();
            foreach (var leftValue in leftValues)
            foreach (var rightValue in rightValues)
            {
                if (!TryApplyBinary(code, leftValue, rightValue, out var result))
                    return ControlFlowValue.Unknown;
                results.Add(result);
                if (results.Count > MaximumFiniteIntegerValues)
                    return ControlFlowValue.Unknown;
            }
            var source =
                code is Code.Add or Code.Sub && left.SourceLocal is not null && right.IsInteger && right.GetIntegers().Take(2).Count() == 1 ? left
                : code == Code.Add && right.SourceLocal is not null && left.IsInteger && left.GetIntegers().Take(2).Count() == 1 ? right
                : ControlFlowValue.Unknown;
            var resultValue = ControlFlowValue.FromIntegers(results, source.SourceLocal);
            return source.Kind == ControlFlowValueKind.Unknown ? resultValue : resultValue with { LoadedLocal = source.LoadedLocal };
        }

        private static bool TryApplyBinary(Code code, int left, int right, out int result)
        {
            result = 0;
            try
            {
                switch (code)
                {
                    case Code.Add:
                        result = unchecked(left + right);
                        return true;
                    case Code.Sub:
                        result = unchecked(left - right);
                        return true;
                    case Code.Mul:
                        result = unchecked(left * right);
                        return true;
                    case Code.Div when right != 0:
                        result = left / right;
                        return true;
                    case Code.Div_Un when right != 0:
                        result = unchecked((int)((uint)left / (uint)right));
                        return true;
                    case Code.Rem when right != 0:
                        result = left % right;
                        return true;
                    case Code.Rem_Un when right != 0:
                        result = unchecked((int)((uint)left % (uint)right));
                        return true;
                    case Code.Xor:
                        result = left ^ right;
                        return true;
                    case Code.And:
                        result = left & right;
                        return true;
                    case Code.Or:
                        result = left | right;
                        return true;
                    case Code.Shl:
                        result = left << (right & 31);
                        return true;
                    case Code.Shr:
                        result = left >> (right & 31);
                        return true;
                    case Code.Shr_Un:
                        result = unchecked((int)((uint)left >> (right & 31)));
                        return true;
                    default:
                        return false;
                }
            }
            catch (OverflowException)
            {
                return false;
            }
        }

        private static ControlFlowValue ApplyUnary(Code code, ControlFlowValue value)
        {
            if (value.IsInteger)
                return ControlFlowValue.FromIntegers(
                    value
                        .GetIntegers()
                        .Select(integer =>
                            code switch
                            {
                                Code.Neg => unchecked(-integer),
                                Code.Not => ~integer,
                                Code.Conv_I1 => unchecked((sbyte)integer),
                                Code.Conv_U1 => (byte)integer,
                                Code.Conv_I2 => unchecked((short)integer),
                                Code.Conv_U2 => (ushort)integer,
                                _ => integer,
                            }
                        )
                );
            return value.Kind == ControlFlowValueKind.RvaAddress && code is Code.Conv_I or Code.Conv_U ? value : ControlFlowValue.Unknown;
        }

        private static ControlFlowValue CompareValue(Code code, ControlFlowValue left, ControlFlowValue right)
        {
            if (left.IsInteger && right.IsInteger)
                return ControlFlowValue.FromIntegers(left.GetIntegers().SelectMany(leftValue => right.GetIntegers().Select(rightValue => CompareIntegers(code, leftValue, rightValue) ? 1 : 0)));
            if (code == Code.Ceq && left.Kind == ControlFlowValueKind.Null && right.Kind == ControlFlowValueKind.Null)
                return new ControlFlowValue(ControlFlowValueKind.Integer, 1);
            return ControlFlowValue.FromIntegers([0, 1]);
        }

        private static bool? Compare(Code code, ControlFlowValue left, ControlFlowValue right)
        {
            if (left.IsInteger && right.IsInteger)
            {
                var results = left.GetIntegers().SelectMany(leftValue => right.GetIntegers().Select(rightValue => CompareIntegers(code, leftValue, rightValue))).Distinct().Take(2).ToArray();
                return results.Length == 1 ? results[0] : null;
            }
            if (code == Code.Ceq && left.Kind == ControlFlowValueKind.Null && right.Kind == ControlFlowValueKind.Null)
                return true;
            if (code == Code.Ceq && left.Kind == ControlFlowValueKind.Array && right.Kind == ControlFlowValueKind.Null)
                return left.ArrayMayBeNull ? null : false;
            if (code == Code.Ceq && left.Kind == ControlFlowValueKind.Null && right.Kind == ControlFlowValueKind.Array)
                return right.ArrayMayBeNull ? null : false;
            return null;
        }

        private static bool CompareIntegers(Code code, int left, int right) =>
            code switch
            {
                Code.Ceq or Code.Beq or Code.Beq_S => left == right,
                Code.Cgt or Code.Bgt or Code.Bgt_S => left > right,
                Code.Cgt_Un or Code.Bgt_Un or Code.Bgt_Un_S => (uint)left > (uint)right,
                Code.Clt or Code.Blt or Code.Blt_S => left < right,
                Code.Clt_Un or Code.Blt_Un or Code.Blt_Un_S => (uint)left < (uint)right,
                Code.Bge or Code.Bge_S => left >= right,
                Code.Bge_Un or Code.Bge_Un_S => (uint)left >= (uint)right,
                Code.Ble or Code.Ble_S => left <= right,
                Code.Ble_Un or Code.Ble_Un_S => (uint)left <= (uint)right,
                _ => false,
            };

        private static bool EvaluateBranch(Code code, ControlFlowState state, out bool? taken)
        {
            taken = null;
            if (code is Code.Brtrue or Code.Brtrue_S or Code.Brfalse or Code.Brfalse_S)
            {
                if (!TryPop(state, out var value))
                    return false;
                if (value.IsInteger)
                {
                    var results = value.GetIntegers().Select(integer => code is Code.Brtrue or Code.Brtrue_S ? integer != 0 : integer == 0).Distinct().Take(2).ToArray();
                    taken = results.Length == 1 ? results[0] : null;
                }
                else if (value.Kind == ControlFlowValueKind.Null)
                    taken = code is Code.Brfalse or Code.Brfalse_S;
                else if (value.Kind == ControlFlowValueKind.Array)
                    taken = value.ArrayMayBeNull ? null : code is Code.Brtrue or Code.Brtrue_S;
                return true;
            }
            if (!TryPop(state, out var right) || !TryPop(state, out var left))
                return false;
            if (code is Code.Beq or Code.Beq_S)
                taken = Compare(Code.Ceq, left, right);
            else if (code is Code.Bne_Un or Code.Bne_Un_S)
                taken = Compare(Code.Ceq, left, right) is bool equal ? !equal : null;
            else if (left.IsInteger && right.IsInteger)
            {
                var results = left.GetIntegers().SelectMany(leftValue => right.GetIntegers().Select(rightValue => CompareIntegers(code, leftValue, rightValue))).Distinct().Take(2).ToArray();
                taken = results.Length == 1 ? results[0] : null;
            }
            return true;
        }

        private static void AddBranchFact(Instruction instruction, bool? taken, Dictionary<Instruction, BranchFact> branches)
        {
            if (!branches.TryGetValue(instruction, out var fact))
                branches[instruction] = fact = new BranchFact();
            fact.Add(taken);
        }

        private static void AddSwitchTarget(Instruction instruction, Instruction? target, Dictionary<Instruction, BranchFact> branches)
        {
            if (!branches.TryGetValue(instruction, out var fact))
                branches[instruction] = fact = new BranchFact();
            fact.AddSwitchTarget(target);
        }

        private static void AddSwitchValue(Instruction instruction, ControlFlowValue value, Dictionary<Instruction, BranchFact> branches)
        {
            if (!branches.TryGetValue(instruction, out var fact))
                branches[instruction] = fact = new BranchFact();
            fact.ObserveSwitchValue(value);
        }

        private static void AddUnknownSwitchTarget(Instruction instruction, Dictionary<Instruction, BranchFact> branches)
        {
            if (!branches.TryGetValue(instruction, out var fact))
                branches[instruction] = fact = new BranchFact();
            fact.AddUnknownSwitchTarget();
        }

        private static bool IsConditionalBranch(Code code) =>
            code
                is Code.Brtrue
                    or Code.Brtrue_S
                    or Code.Brfalse
                    or Code.Brfalse_S
                    or Code.Beq
                    or Code.Beq_S
                    or Code.Bne_Un
                    or Code.Bne_Un_S
                    or Code.Bge
                    or Code.Bge_S
                    or Code.Bge_Un
                    or Code.Bge_Un_S
                    or Code.Bgt
                    or Code.Bgt_S
                    or Code.Bgt_Un
                    or Code.Bgt_Un_S
                    or Code.Ble
                    or Code.Ble_S
                    or Code.Ble_Un
                    or Code.Ble_Un_S
                    or Code.Blt
                    or Code.Blt_S
                    or Code.Blt_Un
                    or Code.Blt_Un_S;

        private static bool IsLoadElement(Code code) => code is Code.Ldelem or Code.Ldelem_Ref or Code.Ldelem_I or Code.Ldelem_I1 or Code.Ldelem_U1 or Code.Ldelem_I2 or Code.Ldelem_U2 or Code.Ldelem_I4 or Code.Ldelem_U4 or Code.Ldelem_I8 or Code.Ldelem_R4 or Code.Ldelem_R8;

        private static bool IsStoreElement(Code code) => code is Code.Stelem or Code.Stelem_Ref or Code.Stelem_I or Code.Stelem_I1 or Code.Stelem_I2 or Code.Stelem_I4 or Code.Stelem_I8 or Code.Stelem_R4 or Code.Stelem_R8;
    }
}
