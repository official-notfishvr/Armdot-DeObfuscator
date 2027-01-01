using System.Collections.Generic;
using System.Linq;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using Fishy.Processing.Api;

namespace Fishy.Deobfuscation.ArmDot.Strings;

[TransformCommand("deobfuscator", "armdot-strings", Order = 30, Aliases = ["armdot"], IncludeInFull = true)]
public sealed class StringDeobfuscator : ITransform
{
    private const int MaximumRecoveredStringLength = 65_536;

    public string Name => "Armdot strings";

    public int Apply(ProcessingContext context)
    {
        var changed = 0;
        var stringMethods = context.Module.GetTypes().SelectMany(type => type.Methods).ToArray();
        var stringProcessed = 0;
        foreach (var method in stringMethods)
        {
            stringProcessed++;
            context.ReportMethodProgress(Name, stringProcessed, stringMethods.Length);

            if (!method.HasBody)
                continue;

            var instructions = method.Body.Instructions;
            for (var index = 0; index < instructions.Count; index++)
            {
                if (!TryDecode(instructions, index, out var end, out var value) || !CanReplace(method.Body, index, end))
                    continue;

                instructions[index].OpCode = OpCodes.Ldstr;
                instructions[index].Operand = value;
                for (var remove = end; remove > index; remove--)
                    instructions.RemoveAt(remove);

                changed++;
            }
        }

        return changed;
    }

    private static bool TryDecode(IList<Instruction> instructions, int start, out int end, out string value)
    {
        end = start;
        value = string.Empty;
        if (
            start + 3 >= instructions.Count
            || !TryGetInt(instructions[start], out var length)
            || length < 0
            || length > MaximumRecoveredStringLength
            || instructions[start + 1].OpCode != OpCodes.Newarr
            || instructions[start + 1].Operand is not ITypeDefOrRef elementType
            || elementType.FullName != "System.Char"
            || instructions[start + 2].OpCode != OpCodes.Dup
            || !IsStloc(instructions[start + 3])
        )
            return false;

        var chars = new char[length];
        var cursor = start + 4;
        var assigned = new bool[length];
        var assignedCount = 0;
        while (cursor < instructions.Count && !IsStringCharArrayConstructor(instructions[cursor]))
        {
            if (instructions[cursor].OpCode.Code == Code.Nop)
            {
                cursor++;
                continue;
            }

            if (cursor + 2 >= instructions.Count || !IsLdloc(instructions[cursor]) || !TryGetInt(instructions[cursor + 1], out var charIndex) || (uint)charIndex >= (uint)length || assigned[charIndex])
                return false;

            if (!TryDecodeCharacter(instructions, cursor + 2, out var expressionEnd, out var character))
            {
                return false;
            }
            if (expressionEnd + 1 >= instructions.Count || instructions[expressionEnd + 1].OpCode != OpCodes.Stelem_I2)
                return false;

            chars[charIndex] = character;
            assigned[charIndex] = true;
            assignedCount++;
            cursor = expressionEnd + 2;
        }

        if (cursor >= instructions.Count || !IsStringCharArrayConstructor(instructions[cursor]) || assignedCount != length)
            return false;

        end = cursor;
        value = new string(chars);
        return true;
    }

    private static bool TryDecodeCharacter(IList<Instruction> instructions, int start, out int end, out char value)
    {
        end = start;
        value = default;
        if (
            start + 7 < instructions.Count
            && instructions[start].OpCode == OpCodes.Ldsflda
            && instructions[start + 1].OpCode == OpCodes.Conv_I
            && TryGetInt(instructions[start + 2], out var offset)
            && instructions[start + 3].OpCode == OpCodes.Add
            && instructions[start + 4].OpCode == OpCodes.Ldind_U1
            && instructions[start + 5].OpCode == OpCodes.Conv_I4
            && TryGetInt(instructions[start + 6], out var key)
            && instructions[start + 7].OpCode == OpCodes.Xor
            && instructions[start].Operand is IField field
            && field.ResolveFieldDef() is FieldDef fieldDef
            && fieldDef.InitialValue is { Length: > 0 } bytes
            && (uint)offset < (uint)bytes.Length
        )
        {
            end = start + 7;
            value = (char)(bytes[offset] ^ key);
            return true;
        }

        if (start >= instructions.Count || !TryGetInt(instructions[start], out var left))
            return false;

        if (start + 2 < instructions.Count && TryGetInt(instructions[start + 1], out var right) && instructions[start + 2].OpCode == OpCodes.Xor)
        {
            end = start + 2;
            value = (char)(left ^ right);
            return true;
        }

        return false;
    }

    private static bool IsStringCharArrayConstructor(Instruction instruction) =>
        instruction.OpCode == OpCodes.Newobj && instruction.Operand is IMethod { MethodSig.Params.Count: 1 } method && method.Name == ".ctor" && method.DeclaringType.FullName == "System.String" && method.MethodSig.Params[0].FullName == "System.Char[]";

    private static bool CanReplace(CilBody body, int start, int end)
    {
        var instructions = body.Instructions;
        if (start < 0 || end <= start || end >= instructions.Count)
            return false;

        var removed = instructions.Skip(start + 1).Take(end - start).ToHashSet();
        if (instructions.Any(instruction => instruction.Operand is Instruction target && removed.Contains(target) || instruction.Operand is IList<Instruction> targets && targets.Any(removed.Contains)))
            return false;

        foreach (var handler in body.ExceptionHandlers)
            if (new[] { handler.TryStart, handler.TryEnd, handler.HandlerStart, handler.HandlerEnd, handler.FilterStart }.Any(boundary => boundary is not null && removed.Contains(boundary)))
                return false;

        return true;
    }

    private static bool IsLdloc(Instruction instruction) => instruction.OpCode.Code is Code.Ldloc or Code.Ldloc_0 or Code.Ldloc_1 or Code.Ldloc_2 or Code.Ldloc_3;

    private static bool IsStloc(Instruction instruction) => instruction.OpCode.Code is Code.Stloc or Code.Stloc_0 or Code.Stloc_1 or Code.Stloc_2 or Code.Stloc_3;

    private static bool TryGetInt(Instruction instruction, out int value)
    {
        value = 0;
        if (instruction.IsLdcI4())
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
                Code.Ldc_I4_S => (sbyte)instruction.Operand,
                _ => (int)instruction.Operand!,
            };
            return true;
        }

        return false;
    }
}
