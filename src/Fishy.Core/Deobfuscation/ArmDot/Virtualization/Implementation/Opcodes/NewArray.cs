using System;
using System.Collections.Generic;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitNewArray(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        var elementType = context.Vm.Handler.Body.FirstOrDefault(instruction => instruction.OpCode.Code == Code.Newarr)?.Operand as ITypeDefOrRef;
        if (context.Depth == 0 || context.State[^1] != StackKind.Int32 || elementType is null)
        {
            reason = "array allocation has no supported element type or integer length";
            return false;
        }
        var length = context.StackLocal(context.Depth - 1, StackKind.Int32);
        var result = context.StackLocal(context.Depth - 1, StackKind.Object);
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, length));
        context.Instructions.Add(Instruction.Create(OpCodes.Newarr, elementType));
        context.Instructions.Add(Instruction.Create(OpCodes.Stloc, result));
        return true;
    }

    private static bool ApplyNewArray(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (state.Count == 0 || state[^1] != StackKind.Int32)
        {
            reason = "array allocation has no integer length";
            return false;
        }
        state[^1] = StackKind.Object;
        return true;
    }
}
