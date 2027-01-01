using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Fishy.Processing.Api;

namespace Fishy.Deobfuscation.ArmDot.Cleanup;

[TransformCommand("deobfuscator", "armdot-cleanup", Order = 50, Aliases = ["armdot"], IncludeInFull = true)]
public sealed class ArtifactCleanupDeobfuscator : ITransform
{
    private readonly List<string> _diagnostics = [];

    public string Name => "Armdot artifact cleanup";
    public IReadOnlyList<string> Diagnostics => _diagnostics;

    public int Apply(ProcessingContext context)
    {
        _diagnostics.Clear();
        var module = context.Module;
        var (tables, initializers) = ReadPointerTables(module);
        var targets = tables.Values.SelectMany(entries => entries.Values).ToHashSet();
        var removedInitializers = 0;
        var removedDispatchers = 0;
        var removedTargets = 0;
        var removedInitializerCalls = 0;
        var (removedDataFields, removedDataTypes) = RemoveUnreferencedDataTypes(module);

        var dispatchers = Methods(module).Where(method => method.HasBody && method.Name.String.StartsWith("__ArmdotIndirectDispatch", StringComparison.Ordinal)).ToArray();
        var methodReferences = ModuleReferenceIndex.Create(module);
        for (var round = 0; round < dispatchers.Length; round++)
        {
            var removedThisRound = false;
            foreach (var dispatcher in dispatchers)
                if (dispatcher.DeclaringType is not null && dispatcher.IsPrivate && dispatcher.IsStatic && dispatcher != module.EntryPoint && !methodReferences.IsMethodReferenced(dispatcher))
                {
                    dispatcher.DeclaringType.Methods.Remove(dispatcher);
                    methodReferences.RemoveMethod(dispatcher);
                    removedDispatchers++;
                    removedThisRound = true;
                }
            if (!removedThisRound)
                break;
        }

        var (removedPointerInstructions, removedTableFields) = RemoveUnusedPointerTableSetup(module, tables);

        var cleanupMethods = Methods(module).Where(method => method.HasBody).ToArray();
        var cleanupProcessed = 0;
        foreach (var method in cleanupMethods)
        {
            cleanupProcessed++;
            context.ReportMethodProgress(Name, cleanupProcessed, cleanupMethods.Length);
            foreach (var instruction in method.Body!.Instructions)
                if (instruction.OpCode.Code == Code.Call && instruction.Operand is IMethod called && called.ResolveMethodDef() is { } definition && initializers.Contains(definition) && IsOnlyNopsAndRet(definition))
                {
                    instruction.OpCode = OpCodes.Nop;
                    instruction.Operand = null;
                    removedInitializerCalls++;
                }
        }

        methodReferences = ModuleReferenceIndex.Create(module);
        foreach (var initializer in initializers.ToArray())
            if (initializer != module.GlobalType.FindStaticConstructor() && initializer.DeclaringType is not null && IsOnlyNopsAndRet(initializer) && !methodReferences.IsMethodReferenced(initializer))
            {
                initializer.DeclaringType.Methods.Remove(initializer);
                methodReferences.RemoveMethod(initializer);
                removedInitializers++;
            }

        var pendingTargets = targets.Where(target => target.Module == module && target.DeclaringType is not null && target.IsPrivate && target.IsStatic && target != module.EntryPoint && !target.HasOverrides).ToArray();
        for (var round = 0; round < pendingTargets.Length; round++)
        {
            var removedThisRound = false;
            foreach (var target in pendingTargets)
                if (target.DeclaringType is not null && !methodReferences.IsMethodReferenced(target))
                {
                    target.DeclaringType.Methods.Remove(target);
                    methodReferences.RemoveMethod(target);
                    removedTargets++;
                    removedThisRound = true;
                }
            if (!removedThisRound)
                break;
        }

        var fieldReferences = ModuleReferenceIndex.Create(module);
        foreach (var field in tables.Keys)
            if (field.DeclaringType is not null && field.IsStatic && !field.IsPublic && !fieldReferences.IsFieldReferenced(field))
            {
                field.DeclaringType.Fields.Remove(field);
                removedTableFields++;
            }

        var removedEmptyConstructors = RemoveEmptyStaticConstructors(module);
        var (moreDataFields, moreDataTypes) = RemoveUnreferencedDataTypes(module);
        removedDataFields += moreDataFields;
        removedDataTypes += moreDataTypes;

        if (removedInitializerCalls + removedPointerInstructions + removedInitializers + removedDispatchers + removedTargets + removedTableFields + removedEmptyConstructors + removedDataFields + removedDataTypes > 0)
            _diagnostics.Add(
                $"removed {removedInitializerCalls} calls to empty table initializer(s), {removedInitializers} unused table initializer(s), {removedDispatchers} unused indirect dispatcher(s), {removedTargets} unreferenced table handler(s), {removedTableFields} dead pointer table field(s), {removedEmptyConstructors} empty type initializer(s), {removedDataFields} unreferenced data field(s), and {removedDataTypes} unused data type(s)"
            );

        return removedInitializerCalls + removedPointerInstructions + removedInitializers + removedDispatchers + removedTargets + removedTableFields + removedEmptyConstructors + removedDataFields + removedDataTypes;
    }

    private static (int RemovedInstructions, int RemovedFields) RemoveUnusedPointerTableSetup(ModuleDef module, Dictionary<FieldDef, Dictionary<int, MethodDef>> tables)
    {
        if (tables.Count == 0)
            return (0, 0);

        var setupInstructions = tables.Keys.ToDictionary(field => field, _ => new HashSet<Instruction>());
        foreach (var method in Methods(module).Where(method => method.HasBody && method.Body!.ExceptionHandlers.Count == 0))
        {
            var instructions = method.Body!.Instructions;
            var branchTargets = GetBranchTargets(instructions);
            for (var index = 0; index < instructions.Count; index++)
            {
                if (
                    index >= 3
                    && instructions[index].OpCode.Code == Code.Stelem_I
                    && instructions[index - 1] is { OpCode.Code: Code.Ldftn }
                    && instructions[index - 2].IsLdcI4()
                    && instructions[index - 3] is { OpCode.Code: Code.Ldsfld, Operand: IField entryField }
                    && entryField.ResolveFieldDef() is { } entryTable
                    && setupInstructions.TryGetValue(entryTable, out var entrySetup)
                )
                    AddRange(entrySetup, instructions, index - 3, 4, branchTargets);

                if (
                    index >= 2
                    && instructions[index].OpCode.Code == Code.Stsfld
                    && instructions[index].Operand is IField arrayField
                    && arrayField.ResolveFieldDef() is { } arrayTable
                    && setupInstructions.TryGetValue(arrayTable, out var arraySetup)
                    && instructions[index - 1].OpCode.Code == Code.Newarr
                    && instructions[index - 1].Operand?.ToString() == "System.IntPtr"
                    && instructions[index - 2].IsLdcI4()
                )
                    AddRange(arraySetup, instructions, index - 2, 3, branchTargets);
            }
        }

        var fieldsWithOtherReferences = new HashSet<FieldDef>();
        foreach (var method in Methods(module).Where(method => method.HasBody))
        foreach (var instruction in method.Body!.Instructions)
            if (instruction.Operand is IField reference && reference.ResolveFieldDef() is { } field && setupInstructions.TryGetValue(field, out var recognizedSetup) && !recognizedSetup.Contains(instruction))
                fieldsWithOtherReferences.Add(field);

        var safeFields = new HashSet<FieldDef>();
        foreach (var (field, recognizedSetup) in setupInstructions)
        {
            if (recognizedSetup.Count > 0 && !fieldsWithOtherReferences.Contains(field))
                safeFields.Add(field);
        }

        var removedInstructions = 0;
        foreach (var field in safeFields)
        foreach (var instruction in setupInstructions[field])
        {
            instruction.OpCode = OpCodes.Nop;
            instruction.Operand = null;
            removedInstructions++;
        }

        return (removedInstructions, 0);

        static void AddRange(HashSet<Instruction> destination, IList<Instruction> instructions, int start, int count, HashSet<Instruction> branchTargets)
        {
            var range = instructions.Skip(start).Take(count).ToArray();
            if (range.Any(branchTargets.Contains))
                return;
            destination.UnionWith(range);
        }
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

    private static bool IsOnlyNopsAndRet(MethodDef method) =>
        method.HasBody
        && method.Body!.ExceptionHandlers.Count == 0
        && method.Body.Instructions.Count > 0
        && method.Body.Instructions[^1].OpCode.Code == Code.Ret
        && method.Body.Instructions.Count(instruction => instruction.OpCode.Code == Code.Ret) == 1
        && method.Body.Instructions.All(instruction => instruction.OpCode.Code is Code.Nop or Code.Ret);

    private static (Dictionary<FieldDef, Dictionary<int, MethodDef>> Tables, HashSet<MethodDef> Initializers) ReadPointerTables(ModuleDef module)
    {
        var tables = new Dictionary<FieldDef, Dictionary<int, MethodDef>>();
        var initializers = new HashSet<MethodDef>();
        foreach (var method in Methods(module).Where(method => method.HasBody))
        {
            var instructions = method.Body.Instructions;
            var found = false;
            for (var index = 3; index < instructions.Count; index++)
            {
                if (
                    instructions[index].OpCode.Code != Code.Stelem_I
                    || instructions[index - 1] is not { OpCode.Code: Code.Ldftn, Operand: IMethod target }
                    || !instructions[index - 2].IsLdcI4()
                    || instructions[index - 3] is not { OpCode.Code: Code.Ldsfld, Operand: IField field }
                    || field.ResolveFieldDef() is not { FieldType.FullName: "System.IntPtr[]" } definition
                    || target.ResolveMethodDef() is not { } targetMethod
                )
                    continue;

                if (!tables.TryGetValue(definition, out var entries))
                    tables[definition] = entries = [];
                entries[instructions[index - 2].GetLdcI4Value()] = targetMethod;
                found = true;
            }

            if (
                found
                && instructions.All(instruction =>
                    instruction.OpCode.Code
                        is Code.Ldc_I4
                            or Code.Ldc_I4_S
                            or Code.Ldc_I4_0
                            or Code.Ldc_I4_1
                            or Code.Ldc_I4_2
                            or Code.Ldc_I4_3
                            or Code.Ldc_I4_4
                            or Code.Ldc_I4_5
                            or Code.Ldc_I4_6
                            or Code.Ldc_I4_7
                            or Code.Ldc_I4_8
                            or Code.Newarr
                            or Code.Stsfld
                            or Code.Ldsfld
                            or Code.Ldftn
                            or Code.Stelem_I
                            or Code.Ret
                            or Code.Nop
                )
            )
                initializers.Add(method);
        }

        return (tables, initializers);
    }

    private static (int RemovedFields, int RemovedTypes) RemoveUnreferencedDataTypes(ModuleDef module)
    {
        var removedFields = 0;
        var removedTypes = 0;
        var candidates = module.GetTypes().Where(IsArmDotDataType).ToArray();
        var references = ModuleReferenceIndex.Create(module);
        foreach (var type in candidates)
        {
            var field = type.Fields[0];
            if (references.IsFieldReferenced(field) || references.IsTypeReferenced(type))
                continue;

            type.Fields.Remove(field);
            removedFields++;
            if (type.Fields.Count != 0 || type.Methods.Count != 0 || type.NestedTypes.Count != 0 || type.Properties.Count != 0 || type.Events.Count != 0 || references.IsTypeReferenced(type))
                continue;

            if (type.DeclaringType is { } declaringType)
                declaringType.NestedTypes.Remove(type);
            else
                module.Types.Remove(type);
            removedTypes++;
        }

        return (removedFields, removedTypes);
    }

    private static bool IsArmDotDataType(TypeDef type)
    {
        if (type.IsPublic || type.IsNestedPublic || type.Methods.Count != 0 || type.NestedTypes.Count != 0 || type.Properties.Count != 0 || type.Events.Count != 0 || type.Fields.Count != 1)
            return false;

        var field = type.Fields[0];
        if (!field.IsStatic || field.IsPublic)
            return false;

        var isRvaData = type.BaseType?.FullName == "System.ValueType" && field.HasFieldRVA && field.FieldType.FullName == type.FullName;
        var isEmptyArmDotFlagHolder = type.BaseType?.FullName == "System.Object" && field.FieldType.FullName == "System.Boolean" && !field.HasFieldRVA && !field.HasConstant && field.Name.String.Length >= 20;
        return isRvaData || isEmptyArmDotFlagHolder;
    }

    private static int RemoveEmptyStaticConstructors(ModuleDef module)
    {
        var removed = 0;
        foreach (var type in module.GetTypes().ToArray())
        {
            var constructor = type.FindStaticConstructor();
            if (
                constructor is null
                || constructor.HasCustomAttributes
                || !constructor.HasBody
                || constructor.Body!.ExceptionHandlers.Count != 0
                || constructor.Body.Instructions.Count == 0
                || constructor.Body.Instructions[^1].OpCode.Code != Code.Ret
                || constructor.Body.Instructions.Count(instruction => instruction.OpCode.Code == Code.Ret) != 1
                || constructor.Body.Instructions.Any(instruction => instruction.OpCode.Code is not Code.Nop and not Code.Ret)
            )
                continue;

            type.Methods.Remove(constructor);
            removed++;
        }

        return removed;
    }

    private static IEnumerable<MethodDef> Methods(ModuleDef module) => module.GetTypes().SelectMany(type => type.Methods);

    private sealed class ModuleReferenceIndex
    {
        private readonly ModuleDef _module;
        private readonly Dictionary<MethodDef, HashSet<MethodDef>> _methodReferrers = [];
        private readonly Dictionary<MethodDef, HashSet<MethodDef>> _methodsBySource = [];
        private readonly Dictionary<FieldDef, HashSet<MethodDef>> _fieldReferrers = [];
        private readonly Dictionary<MethodDef, HashSet<FieldDef>> _fieldsBySource = [];
        private readonly Dictionary<TypeDef, string> _typeReferencesByOwner = [];
        private readonly string _moduleTypeReferences;

        private ModuleReferenceIndex(ModuleDef module)
        {
            _module = module;
            var moduleReferences = new StringBuilder();
            foreach (var attribute in module.CustomAttributes.Concat(module.Assembly?.CustomAttributes ?? []))
                Append(moduleReferences, attribute.TypeFullName);
            _moduleTypeReferences = moduleReferences.ToString();

            foreach (var type in module.GetTypes())
            {
                var typeReferences = new StringBuilder();
                Append(typeReferences, type.BaseType?.FullName);
                foreach (var implementation in type.Interfaces)
                    Append(typeReferences, implementation.Interface?.FullName);
                foreach (var field in type.Fields)
                    Append(typeReferences, field.FieldType.FullName);
                foreach (var method in type.Methods)
                {
                    if (method.MethodSig is { } signature)
                    {
                        Append(typeReferences, signature.RetType.FullName);
                        foreach (var parameter in signature.Params)
                            Append(typeReferences, parameter.FullName);
                    }

                    if (!method.HasBody)
                        continue;
                    foreach (var local in method.Body!.Variables)
                        Append(typeReferences, local.Type.FullName);
                    foreach (var instruction in method.Body.Instructions)
                        Append(typeReferences, instruction.Operand?.ToString());

                    var methodTargets = new HashSet<MethodDef>();
                    foreach (var overrideInfo in method.Overrides)
                    {
                        Add(methodTargets, overrideInfo.MethodBody?.ResolveMethodDef());
                        Add(methodTargets, overrideInfo.MethodDeclaration?.ResolveMethodDef());
                    }
                    var fieldTargets = new HashSet<FieldDef>();
                    foreach (var instruction in method.Body.Instructions)
                    {
                        if (instruction.Operand is IMethod called)
                            Add(methodTargets, called.ResolveMethodDef());
                        if (instruction.Operand is IField referencedField)
                            Add(fieldTargets, referencedField.ResolveFieldDef());
                    }

                    if (methodTargets.Count > 0)
                    {
                        _methodsBySource[method] = methodTargets;
                        foreach (var target in methodTargets)
                        {
                            if (!_methodReferrers.TryGetValue(target, out var sources))
                                _methodReferrers[target] = sources = [];
                            sources.Add(method);
                        }
                    }
                    if (fieldTargets.Count > 0)
                    {
                        _fieldsBySource[method] = fieldTargets;
                        foreach (var target in fieldTargets)
                        {
                            if (!_fieldReferrers.TryGetValue(target, out var sources))
                                _fieldReferrers[target] = sources = [];
                            sources.Add(method);
                        }
                    }
                }
                _typeReferencesByOwner[type] = typeReferences.ToString();
            }
        }

        public static ModuleReferenceIndex Create(ModuleDef module) => new(module);

        public bool IsMethodReferenced(MethodDef target) => _module.EntryPoint == target || _methodReferrers.TryGetValue(target, out var sources) && sources.Any(source => source != target);

        public bool IsFieldReferenced(FieldDef target) => _fieldReferrers.TryGetValue(target, out var sources) && sources.Count > 0;

        public bool IsTypeReferenced(TypeDef target)
        {
            var name = target.FullName;
            if (_moduleTypeReferences.Contains(name, StringComparison.Ordinal))
                return true;
            return _typeReferencesByOwner.Any(pair => pair.Key != target && pair.Value.Contains(name, StringComparison.Ordinal));
        }

        public void RemoveMethod(MethodDef source)
        {
            if (_methodsBySource.Remove(source, out var methods))
                foreach (var target in methods)
                    if (_methodReferrers.TryGetValue(target, out var sources))
                        sources.Remove(source);
            if (_fieldsBySource.Remove(source, out var fields))
                foreach (var target in fields)
                    if (_fieldReferrers.TryGetValue(target, out var sources))
                        sources.Remove(source);
        }

        private static void Add<T>(HashSet<T> values, T? target)
            where T : class
        {
            if (target is not null)
                values.Add(target);
        }

        private static void Append(StringBuilder builder, string? value)
        {
            if (value is not null)
                builder.Append(value).Append('\n');
        }
    }
}
