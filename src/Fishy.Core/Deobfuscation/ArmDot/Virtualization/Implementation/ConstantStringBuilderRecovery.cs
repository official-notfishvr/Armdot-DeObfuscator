using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Fishy.Infrastructure.Api;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static int TryFoldStringBuilderCharacterRuns(MethodDef method)
    {
        if (!method.HasBody)
            return 0;

        var body = method.Body!;
        var instructions = body.Instructions;
        if (instructions.Count < 8)
            return 0;

        var targets = new HashSet<Instruction>();
        foreach (var instruction in instructions)
        {
            if (instruction.Operand is Instruction target)
                targets.Add(target);
            else if (instruction.Operand is Instruction[] switchTargets)
                targets.UnionWith(switchTargets);
        }

        var builderType = new TargetRuntimeReferences(method.Module).Type("System.Text", "StringBuilder");
        var appendString = new MemberRefUser(method.Module, "Append", MethodSig.CreateInstance(new ClassSig(builderType), method.Module.CorLibTypes.String), builderType);
        var foldedCalls = 0;
        for (var start = 0; start + 1 < instructions.Count; start++)
        {
            if (!TryGetInt(instructions[start], out var firstCharacter) || !IsStringBuilderAppendCharacter(instructions[start + 1]))
                continue;

            var characters = new List<char>();
            var cursor = start;
            while (cursor + 1 < instructions.Count && TryGetInt(instructions[cursor], out var character) && IsStringBuilderAppendCharacter(instructions[cursor + 1]))
            {
                characters.Add(unchecked((char)character));
                cursor += 2;
            }
            if (characters.Count < 4 || HasProtectedInteriorInstruction(start, cursor))
                continue;

            instructions[start].OpCode = OpCodes.Ldstr;
            instructions[start].Operand = new string(characters.ToArray());
            instructions[start + 1].Operand = appendString;
            for (var remove = cursor - 1; remove >= start + 2; remove--)
                instructions.RemoveAt(remove);

            foldedCalls += characters.Count - 1;
            start++;
        }

        return foldedCalls;

        bool HasProtectedInteriorInstruction(int startIndex, int endIndex)
        {
            for (var index = startIndex + 1; index < endIndex; index++)
                if (targets.Contains(instructions[index]))
                    return true;

            var interior = instructions.Skip(startIndex + 1).Take(endIndex - startIndex - 1).ToHashSet();
            return body.ExceptionHandlers.Any(handler => interior.Contains(handler.TryStart!) || interior.Contains(handler.TryEnd!) || interior.Contains(handler.HandlerStart!) || interior.Contains(handler.HandlerEnd!) || interior.Contains(handler.FilterStart!));
        }
    }

    private static bool IsStringBuilderAppendCharacter(Instruction instruction) =>
        instruction.OpCode.Code is Code.Call or Code.Callvirt
        && instruction.Operand is IMethod method
        && method.Name == "Append"
        && method.DeclaringType?.FullName == "System.Text.StringBuilder"
        && method.MethodSig is { Params.Count: 1 } signature
        && signature.Params[0].ElementType == ElementType.Char;
}
