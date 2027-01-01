using dnlib.DotNet;
using Fishy.Processing.Api;

namespace Fishy.Deobfuscation.Universal.Names;

[TransformCommand("deobfuscator", "generated-names", Order = 60, Aliases = ["armdot", "noipacator"], IncludeInFull = true)]
public sealed class CompilerGeneratedNameDeobfuscator : ITransform
{
    private const string CompilerGeneratedAttribute = "System.Runtime.CompilerServices.CompilerGeneratedAttribute";

    public string Name => "compiler generated name recovery";

    public int Apply(ProcessingContext context)
    {
        var module = context.Module;
        var types = module.GetTypes().Where(IsCompilerGenerated).ToArray();
        var typeNames = ChooseTypeNames(module, types);
        var generatedMethods = module.GetTypes().SelectMany(type => type.Methods.Select(method => (Type: type, Method: method))).Where(pair => NeedsMethodNameRecovery(pair.Type, pair.Method)).Select(pair => pair.Method).ToArray();
        var methodNames = generatedMethods.ToDictionary(method => method, method => $"Method_{method.MDToken.Rid:X4}");

        if (typeNames.Count == 0 && methodNames.Count == 0)
            return 0;

        var typeReferences = module.GetTypeRefs().Select(reference => (Reference: reference, Definition: reference.ResolveTypeDef())).Where(pair => pair.Definition is not null && pair.Definition.Module == module && typeNames.ContainsKey(pair.Definition)).ToArray();
        var methodReferences = module.GetMemberRefs(new GenericParamContext()).Select(reference => (Reference: reference, Method: reference.ResolveMethodDef())).Where(pair => pair.Method is not null && methodNames.ContainsKey(pair.Method)).ToArray();

        foreach (var (type, name) in typeNames)
            type.Name = name;
        foreach (var (method, name) in methodNames)
            method.Name = name;
        foreach (var pair in typeReferences)
        {
            pair.Reference.Name = typeNames[pair.Definition!];
            pair.Reference.Namespace = pair.Definition!.Namespace;
        }
        foreach (var pair in methodReferences)
            pair.Reference.Name = methodNames[pair.Method!];

        return typeNames.Count + methodNames.Count;
    }

    private static Dictionary<TypeDef, string> ChooseTypeNames(ModuleDef module, TypeDef[] generatedTypes)
    {
        var renameCandidates = generatedTypes.Where(type => NeedsTypeNameRecovery(type.Name.String)).OrderBy(type => type.MDToken.Rid).ToArray();
        var names = new Dictionary<TypeDef, string>();
        foreach (var type in renameCandidates)
        {
            var baseName = GetTypeNameHint(type);
            if (type.HasGenericParameters)
                baseName += $"`{type.GenericParameters.Count}";

            var siblings = type.DeclaringType?.NestedTypes ?? module.Types;
            var usedNames = siblings.Where(sibling => sibling != type).Select(sibling => names.GetValueOrDefault(sibling, sibling.Name.String)).ToHashSet(StringComparer.Ordinal);
            var candidate = baseName;
            for (var suffix = 2; usedNames.Contains(candidate); suffix++)
                candidate = $"{baseName}_{suffix}";
            names[type] = candidate;
        }

        return names;
    }

    private static bool IsCompilerGenerated(TypeDef type) => HasAttribute(type.CustomAttributes, CompilerGeneratedAttribute) || HasCompilerGeneratedTypeShape(type.Name.String);

    private static bool NeedsTypeNameRecovery(string name) => !IsIdentifier(name) || LooksLikeOpaqueName(name);

    private static string GetTypeNameHint(TypeDef type)
    {
        var name = type.Name.String;
        if (name.Contains("DisplayClass", StringComparison.OrdinalIgnoreCase))
            return "DisplayContext";
        if (name.Contains("Iterator", StringComparison.OrdinalIgnoreCase) || name.Contains("d__", StringComparison.Ordinal))
            return "StateMachine";
        if (name.Contains("AnonType", StringComparison.OrdinalIgnoreCase) || name.Contains("AnonymousType", StringComparison.OrdinalIgnoreCase))
            return "AnonymousType";
        if (name.StartsWith("<>c", StringComparison.Ordinal) || name.StartsWith("<>9", StringComparison.Ordinal))
            return "DelegateCache";

        return $"GeneratedType_{type.MDToken.Rid:X4}";
    }

    private static bool NeedsMethodNameRecovery(TypeDef declaringType, MethodDef method)
    {
        if (method.IsConstructor || method.IsSpecialName || method.IsRuntimeSpecialName || method.IsVirtual || method.HasOverrides || method.Name.String is ".ctor" or ".cctor")
            return false;

        var generated = IsCompilerGenerated(declaringType) || HasAttribute(method.CustomAttributes, CompilerGeneratedAttribute) || IsCompilerGeneratedMethodShape(method.Name.String);
        return generated && !IsIdentifier(method.Name.String);
    }

    private static bool HasCompilerGeneratedTypeShape(string name) =>
        name.StartsWith("<>", StringComparison.Ordinal) || name.StartsWith("<", StringComparison.Ordinal) && (name.Contains("DisplayClass", StringComparison.Ordinal) || name.Contains("d__", StringComparison.Ordinal) || name.Contains("c__", StringComparison.Ordinal));

    private static bool IsCompilerGeneratedMethodShape(string name) => name.StartsWith("<", StringComparison.Ordinal) && (name.Contains(">b__", StringComparison.Ordinal) || name.Contains(">g__", StringComparison.Ordinal) || name.Contains(">m__", StringComparison.Ordinal));

    private static bool LooksLikeOpaqueName(string name)
    {
        if (name.Length < 32)
            return false;

        var transitions = 0;
        for (var index = 1; index < name.Length; index++)
            if (char.IsLetter(name[index - 1]) && char.IsLetter(name[index]) && char.IsUpper(name[index - 1]) != char.IsUpper(name[index]))
                transitions++;

        return transitions >= 10 || name.All(character => !char.IsLetter(character) || char.IsUpper(character));
    }

    private static bool IsIdentifier(string name)
    {
        if (string.IsNullOrEmpty(name) || !(char.IsLetter(name[0]) || name[0] == '_'))
            return false;

        return name.Skip(1).All(character => char.IsLetterOrDigit(character) || character == '_');
    }

    private static bool HasAttribute(CustomAttributeCollection attributes, string fullName) => attributes.Any(attribute => attribute.AttributeType.FullName == fullName);
}
