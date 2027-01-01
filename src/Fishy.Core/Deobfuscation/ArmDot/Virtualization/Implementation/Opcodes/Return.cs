using System;
using System.Collections.Generic;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitReturn(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (context.Method.MethodSig!.RetType.ElementType != ElementType.Void)
        {
            if (context.Depth == 0 || !TryGetStackKind(context.Method.MethodSig.RetType, out var returnKind))
            {
                reason = "return value type is unsupported";
                return false;
            }
            context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 1, returnKind)));
        }
        context.Instructions.Add(Instruction.Create(OpCodes.Ret));
        return true;
    }

    private static bool ApplyReturn(MethodDef method, List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (method.MethodSig!.RetType.ElementType != ElementType.Void && (!TryGetStackKind(method.MethodSig.RetType, out var returnKind) || state.Count == 0 || state[^1] != returnKind))
        {
            reason = "return value does not match the method signature";
            return false;
        }
        state.Clear();
        return true;
    }
}
