using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static (int Resources, int ByteLoops) RestoreEmbeddedResourceAssemblies(ModuleDef module)
    {
        var restoredResourceCount = 0;
        var decodedByteLoops = 0;
        foreach (var method in module.GetTypes().SelectMany(type => type.Methods).Where(method => method.HasBody))
        {
            if (!TryFindXorDecodedAssemblyPayload(method, out var field, out var xorKey, out var keyInstruction, out var xorInstruction))
                continue;

            var decoded = field.InitialValue.ToArray();
            for (var index = 0; index < decoded.Length; index++)
                decoded[index] ^= xorKey;

            ModuleDefMD payload;
            try
            {
                payload = ModuleDefMD.Load(decoded);
            }
            catch
            {
                continue;
            }

            using (payload)
            {
                var payloadTypes = payload.GetTypes().Take(9).Count();
                if (payloadTypes > 8 || payload.Resources.Count < 8 || payload.Resources.Any(resource => resource is not EmbeddedResource))
                    continue;

                var additions = new List<EmbeddedResource>();
                var conflict = false;
                foreach (var resource in payload.Resources.Cast<EmbeddedResource>())
                {
                    var data = resource.CreateReader().ToArray();
                    var existing = module.Resources.FirstOrDefault(candidate => candidate.Name == resource.Name);
                    if (existing is null)
                    {
                        additions.Add(new EmbeddedResource(resource.Name, data, resource.Attributes));
                        continue;
                    }

                    if (existing is not EmbeddedResource existingEmbedded || !existingEmbedded.CreateReader().ToArray().AsSpan().SequenceEqual(data))
                    {
                        conflict = true;
                        break;
                    }
                }

                if (conflict)
                    continue;
                foreach (var resource in additions)
                    module.Resources.Add(resource);
                restoredResourceCount += additions.Count;

                var fieldIsExclusiveToLoader = !module
                    .GetTypes()
                    .SelectMany(type => type.Methods)
                    .Where(candidate => candidate.HasBody && !ReferenceEquals(candidate, method))
                    .SelectMany(candidate => candidate.Body!.Instructions)
                    .Any(instruction => instruction.Operand is IField reference && reference.ResolveFieldDef()?.MDToken == field.MDToken);
                if (fieldIsExclusiveToLoader)
                {
                    field.InitialValue = decoded;
                    keyInstruction.OpCode = OpCodes.Nop;
                    keyInstruction.Operand = null;
                    xorInstruction.OpCode = OpCodes.Nop;
                    xorInstruction.Operand = null;
                    decodedByteLoops++;
                }
            }
        }

        return (restoredResourceCount, decodedByteLoops);
    }

    private static bool TryFindXorDecodedAssemblyPayload(MethodDef method, out FieldDef field, out byte xorKey, out Instruction keyInstruction, out Instruction xorInstruction)
    {
        field = null!;
        xorKey = 0;
        keyInstruction = null!;
        xorInstruction = null!;
        var instructions = method.Body!.Instructions;
        var hasAssemblyLoad = instructions.Any(instruction =>
            instruction.OpCode.Code is Code.Call or Code.Callvirt
            && instruction.Operand is IMethod called
            && called.Name == "Load"
            && called.DeclaringType?.FullName is "System.AppDomain" or "System.Reflection.Assembly"
            && called.MethodSig is { Params.Count: 1 } signature
            && signature.Params[0].FullName == "System.Byte[]"
        );
        if (
            !hasAssemblyLoad
            || !instructions.Any(instruction => instruction.OpCode.Code == Code.Stelem_I1)
            || !instructions.Any(instruction => instruction.OpCode.Code is Code.Br or Code.Br_S && instruction.Operand is Instruction target && instructions.IndexOf(target) < instructions.IndexOf(instruction))
        )
            return false;

        for (var index = 0; index + 2 < instructions.Count; index++)
        {
            if (instructions[index].OpCode.Code != Code.Ldind_I1 || !TryGetInt(instructions[index + 1], out var key) || key is < 0 or > byte.MaxValue || instructions[index + 2].OpCode.Code != Code.Xor)
                continue;

            var candidate = instructions.Where(instruction => instruction.OpCode.Code == Code.Ldsflda).Select(instruction => (instruction.Operand as IField)?.ResolveFieldDef()).FirstOrDefault(candidate => candidate is { HasFieldRVA: true, IsInitOnly: true, InitialValue.Length: > 0 });
            if (candidate is null || !instructions.Any(instruction => instruction.OpCode.Code == Code.Newarr && instructions.IndexOf(instruction) > 0 && TryGetInt(instructions[instructions.IndexOf(instruction) - 1], out var length) && length == candidate.InitialValue.Length))
                continue;

            field = candidate;
            xorKey = (byte)key;
            keyInstruction = instructions[index + 1];
            xorInstruction = instructions[index + 2];
            return true;
        }

        return false;
    }
}
