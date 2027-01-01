using dnlib.DotNet;
using Fishy.Processing.Api;

namespace Fishy.Deobfuscation.Universal.Names
{
    [TransformCommand("deobfuscator", "name", Order = 80, IncludeInFull = true)]
    public sealed class NameDeobfuscator(NameDeobfuscationOptions? options = null) : ITransform
    {
        public string Name => "readable renaming";

        public int Apply(ProcessingContext c)
        {
            options ??= new NameDeobfuscationOptions();

            var allMethods = c.Module.GetTypes().SelectMany(t => t.Methods).ToArray();
            var methods = allMethods.Where(m => m.DeclaringType?.IsEnum != true && !m.IsConstructor && !m.IsSpecialName && !m.IsRuntimeSpecialName).Where(m => !options.OnlyObfuscated || LooksObfuscated(m.Name)).ToArray();
            var methodNames = methods.Select((method, index) => (method, name: $"Method_{index:D3}")).ToDictionary(item => item.method, item => item.name);

            var fieldNames = new Dictionary<FieldDef, string>();
            var fieldIndex = 0;
            foreach (var field in c.Module.GetTypes().SelectMany(t => t.Fields))
            {
                if (field.DeclaringType?.IsEnum != true && (!options.OnlyObfuscated || LooksObfuscated(field.Name)))
                    fieldNames[field] = $"Field_{fieldIndex++:D3}";
            }

            var memberReferences = c.Module.GetMemberRefs(new GenericParamContext()).Select(reference => (Reference: reference, Method: reference.ResolveMethodDef(), Field: reference.ResolveFieldDef())).ToArray();

            foreach (var (reference, method, field) in memberReferences)
            {
                if (method is not null && methodNames.TryGetValue(method, out var methodName))
                    reference.Name = methodName;
                else if (field is not null && fieldNames.TryGetValue(field, out var fieldName))
                    reference.Name = fieldName;
            }

            foreach (var (method, name) in methodNames)
                method.Name = name;
            foreach (var (field, name) in fieldNames)
                field.Name = name;

            var parameterCount = 0;
            foreach (var method in allMethods.Where(method => method.DeclaringType?.IsEnum != true && (method.IsConstructor || (!method.IsSpecialName && !method.IsRuntimeSpecialName))))
            {
                var parameterIndex = 0;
                foreach (var parameter in method.Parameters.Where(parameter => !parameter.IsHiddenThisParameter))
                {
                    if (!options.OnlyObfuscated || LooksObfuscated(parameter.Name))
                    {
                        parameter.Name = $"Parameter_{parameterIndex:D3}";
                        parameterCount++;
                    }

                    parameterIndex++;
                }
            }

            return methodNames.Count + fieldNames.Count + parameterCount;
        }

        private static bool LooksObfuscated(string name)
        {
            if (string.IsNullOrWhiteSpace(name) || name[0] == '<')
                return false;

            var identifierCharacters = name.Where(char.IsLetterOrDigit).ToArray();
            if (identifierCharacters.Length >= 4 && identifierCharacters.Distinct().Take(3).Count() <= 2)
                return true;

            return name.Any(character =>
            {
                var category = char.GetUnicodeCategory(character);
                return category is System.Globalization.UnicodeCategory.PrivateUse or System.Globalization.UnicodeCategory.OtherNotAssigned or System.Globalization.UnicodeCategory.Format;
            });
        }
    }
}
