using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Fishy.Infrastructure.Api;

namespace Fishy.Infrastructure.Implementation;

internal static class InjectHelper
{
    public static TypeDef Inject(TypeDef source, ModuleDef target)
    {
        var context = new Context(target);
        var type = new TypeDefUser(source.Namespace, source.Name, target.CorLibTypes.Object.TypeDefOrRef) { Attributes = source.Attributes };
        context.Types[source] = type;
        foreach (var field in source.Fields)
        {
            var clone = new FieldDefUser(field.Name) { Attributes = field.Attributes };
            context.Fields[field] = clone;
            type.Fields.Add(clone);
        }
        foreach (var field in source.Fields)
            context.Fields[field].Signature = context.Importer.Import(field.Signature);
        foreach (var method in source.Methods)
        {
            var clone = new MethodDefUser(method.Name, null, method.ImplAttributes, method.Attributes);
            context.Methods[method] = clone;
            type.Methods.Add(clone);
        }
        foreach (var method in source.Methods)
            CopyMethod(method, context);
        return type;
    }

    private static void CopyMethod(MethodDef source, Context context)
    {
        var target = context.Methods[source];
        target.Signature = context.Importer.Import(source.Signature);
        target.Parameters.UpdateParameterTypes();
        if (!source.HasBody)
            return;
        target.Body = new CilBody(source.Body.InitLocals, [], [], []) { MaxStack = source.Body.MaxStack };
        var map = new Dictionary<object, object>();
        foreach (var local in source.Body.Variables)
        {
            var clone = new Local(context.Importer.Import(local.Type));
            target.Body.Variables.Add(clone);
            map[local] = clone;
        }
        foreach (var instruction in source.Body.Instructions)
        {
            var clone = new Instruction(instruction.OpCode, instruction.Operand);
            switch (clone.Operand)
            {
                case IType type:
                    clone.Operand = context.Importer.Import(type);
                    break;
                case IMethod method:
                    clone.Operand = context.Importer.Import(method);
                    break;
                case IField field:
                    clone.Operand = context.Importer.Import(field);
                    break;
            }
            target.Body.Instructions.Add(clone);
            map[instruction] = clone;
        }
        foreach (var instruction in target.Body.Instructions)
        {
            if (instruction.Operand is Instruction branch && map.TryGetValue(branch, out var mapped))
                instruction.Operand = mapped;
            else if (instruction.Operand is Instruction[] branches)
                instruction.Operand = branches.Select(branch => (Instruction)map[branch]).ToArray();
            else if (instruction.Operand is Local local && map.TryGetValue(local, out var mappedLocal))
                instruction.Operand = mappedLocal;
        }
        foreach (var handler in source.Body.ExceptionHandlers)
            target.Body.ExceptionHandlers.Add(
                new ExceptionHandler(handler.HandlerType)
                {
                    CatchType = handler.CatchType is null ? null : context.Importer.Import(handler.CatchType),
                    TryStart = (Instruction)map[handler.TryStart],
                    TryEnd = (Instruction)map[handler.TryEnd],
                    HandlerStart = (Instruction)map[handler.HandlerStart],
                    HandlerEnd = (Instruction)map[handler.HandlerEnd],
                    FilterStart = handler.FilterStart is null ? null : (Instruction)map[handler.FilterStart],
                }
            );
        target.Body.SimplifyMacros(target.Parameters);
    }

    private sealed class Context : ImportMapper
    {
        private readonly ModuleDef target;
        public Dictionary<TypeDef, TypeDef> Types { get; } = [];
        public Dictionary<MethodDef, MethodDef> Methods { get; } = [];
        public Dictionary<FieldDef, FieldDef> Fields { get; } = [];
        public Importer Importer { get; }

        public Context(ModuleDef target)
        {
            this.target = target;
            Importer = new Importer(target, ImporterOptions.TryToUseTypeDefs, new GenericParamContext(), this);
        }

        public override ITypeDefOrRef? Map(ITypeDefOrRef source)
        {
            if (source is null)
                return null;
            if (source is TypeDef typeDef && Types.TryGetValue(typeDef, out var mapped))
                return mapped;
            if (source.Namespace != null && (source.Namespace.StartsWith("System", StringComparison.Ordinal) || source.Namespace.StartsWith("Microsoft", StringComparison.Ordinal)))
            {
                if (source is TypeRef frameworkTypeRef && !String.Equals(target.CorLibTypes.AssemblyRef.Name.String, "mscorlib", StringComparison.OrdinalIgnoreCase))
                    return ImportFrameworkType(frameworkTypeRef);
                return target.CorLibTypes.GetTypeRef(source.Namespace, source.Name);
            }
            if (source is TypeRef fallbackTypeRef)
                return target.CorLibTypes.GetTypeRef(fallbackTypeRef.Namespace ?? string.Empty, fallbackTypeRef.Name ?? string.Empty);
            return null;
        }

        private TypeRef ImportFrameworkType(TypeRef source)
        {
            var targetRuntime = new TargetRuntimeReferences(target);
            var targetFrameworkType = targetRuntime.FrameworkType(source);
            if (!ReferenceEquals(targetFrameworkType, source))
                return targetFrameworkType;

            IResolutionScope resolutionScope = source.ResolutionScope switch
            {
                AssemblyRef assemblyRef => (IResolutionScope)ImportAssemblyRef(assemblyRef),
                TypeRef declaringType => ImportFrameworkType(declaringType),
                ModuleDef => target,
                _ => target.CorLibTypes.AssemblyRef,
            };
            return new TypeRefUser(target, source.Namespace ?? string.Empty, source.Name ?? string.Empty, resolutionScope);
        }

        private AssemblyRef ImportAssemblyRef(AssemblyRef source)
        {
            var existing = target.GetAssemblyRefs().FirstOrDefault(reference => reference.FullName == source.FullName);
            if (existing is not null)
                return existing;

            var imported = new AssemblyRefUser(source);
            target.UpdateRowId(imported);
            return imported;
        }

        public override IMethod? Map(MethodDef source) => Methods.TryGetValue(source, out var mapped) ? mapped : null;

        public override IField? Map(FieldDef source) => Fields.TryGetValue(source, out var mapped) ? mapped : null;

        public override MemberRef? Map(MemberRef source)
        {
            if (source.Class is not ITypeDefOrRef declaringType)
                return null;

            var namespaceName = declaringType.Namespace ?? string.Empty;
            if (!namespaceName.StartsWith("System", StringComparison.Ordinal) && !namespaceName.StartsWith("Microsoft", StringComparison.Ordinal))
                return null;

            var importedType = Importer.Import(declaringType);
            if (source.Signature is MethodSig methodSignature)
                return new MemberRefUser(target, source.Name, Importer.Import(methodSignature), importedType);
            if (source.Signature is FieldSig fieldSignature)
                return new MemberRefUser(target, source.Name, Importer.Import(fieldSignature), importedType);
            return null;
        }
    }
}
