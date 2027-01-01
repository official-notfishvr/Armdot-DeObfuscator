using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Infrastructure.Implementation;

internal sealed partial class ControlFlowGraph
{
    public static void AppendObjectStackPush(IList<Instruction> output, Local stack, Local stackPointer, Local valueTemporary)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(stack);
        ArgumentNullException.ThrowIfNull(stackPointer);
        ArgumentNullException.ThrowIfNull(valueTemporary);
        output.Add(Instruction.Create(OpCodes.Stloc, valueTemporary));
        output.Add(Instruction.Create(OpCodes.Ldloc, stack));
        output.Add(Instruction.Create(OpCodes.Ldloc, stackPointer));
        output.Add(Instruction.Create(OpCodes.Ldloc, valueTemporary));
        output.Add(Instruction.Create(OpCodes.Stelem_Ref));
        output.Add(Instruction.Create(OpCodes.Ldloc, stackPointer));
        output.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        output.Add(Instruction.Create(OpCodes.Add));
        output.Add(Instruction.Create(OpCodes.Stloc, stackPointer));
    }

    public static void AppendObjectStackPop(IList<Instruction> output, Local stack, Local stackPointer)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(stack);
        ArgumentNullException.ThrowIfNull(stackPointer);
        output.Add(Instruction.Create(OpCodes.Ldloc, stackPointer));
        output.Add(Instruction.Create(OpCodes.Ldc_I4_1));
        output.Add(Instruction.Create(OpCodes.Sub));
        output.Add(Instruction.Create(OpCodes.Stloc, stackPointer));
        output.Add(Instruction.Create(OpCodes.Ldloc, stack));
        output.Add(Instruction.Create(OpCodes.Ldloc, stackPointer));
        output.Add(Instruction.Create(OpCodes.Ldelem_Ref));
    }

    public static void AppendInt32StackPush(IList<Instruction> output, ModuleDef module, Local stack, Local stackPointer, Local valueTemporary)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(module);
        output.Add(Instruction.Create(OpCodes.Box, module.CorLibTypes.Int32));
        AppendObjectStackPush(output, stack, stackPointer, valueTemporary);
    }

    public static void AppendInt32StackPop(IList<Instruction> output, ModuleDef module, Local stack, Local stackPointer)
    {
        ArgumentNullException.ThrowIfNull(module);
        AppendObjectStackPop(output, stack, stackPointer);
        output.Add(Instruction.Create(OpCodes.Unbox_Any, module.CorLibTypes.Int32));
    }

    public static void AppendValueDispatch(IList<Instruction> output, Local value, IReadOnlyList<int> matchValues, IReadOnlyList<Instruction> labels, Instruction fallback)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(matchValues);
        ArgumentNullException.ThrowIfNull(labels);
        ArgumentNullException.ThrowIfNull(fallback);
        if (matchValues.Count != labels.Count)
            throw new ArgumentException("Each dispatch value must have exactly one target label.", nameof(labels));

        for (var index = 0; index < matchValues.Count; index++)
        {
            output.Add(Instruction.Create(OpCodes.Ldloc, value));
            output.Add(Instruction.Create(OpCodes.Ldc_I4, matchValues[index]));
            output.Add(Instruction.Create(OpCodes.Beq, labels[index]));
        }
        output.Add(Instruction.Create(OpCodes.Br, fallback));
    }
}
