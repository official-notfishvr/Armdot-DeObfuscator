using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace Fishy.Deobfuscation.armdot;

public sealed partial class VirtualizationDeobfuscator
{
    private static bool EmitArrayElement(VmEmissionContext context, bool load, out string reason)
    {
        reason = string.Empty;
        var access = FindArrayElementInstruction(context.Vm.Handler, load);
        if (access is null || !TryGetArrayElementStackKind(access, load, out var elementKind))
        {
            reason = "typed array handler does not identify its element opcode";
            return false;
        }
        var state = context.State;
        if (load)
        {
            var arrayIndex = FindArrayIndex(state);
            if (arrayIndex < 0)
            {
                reason = $"array element load needs an object array followed by an Int32 index (stack: {string.Join(',', state)})";
                return false;
            }
            context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(arrayIndex, StackKind.Object)));
            context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(arrayIndex + 1, StackKind.Int32)));
            context.Instructions.Add(new Instruction(access.OpCode, access.Operand));
            context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(arrayIndex, elementKind)));
            return true;
        }

        var storeIndex = FindArrayStore(state, elementKind);
        if (storeIndex < 0)
        {
            reason = $"array element store needs an object array, Int32 index, and {elementKind} value (stack: {string.Join(',', state)})";
            return false;
        }
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(storeIndex, StackKind.Object)));
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(storeIndex + 1, StackKind.Int32)));
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(storeIndex + 2, elementKind)));
        context.Instructions.Add(new Instruction(access.OpCode, access.Operand));
        return true;
    }

    private static bool ApplyArrayElement(VmInstruction item, List<StackKind> state, bool load, out string reason)
    {
        reason = string.Empty;
        var access = FindArrayElementInstruction(item.Handler, load);
        if (access is null || !TryGetArrayElementStackKind(access, load, out var elementKind))
        {
            reason = "typed array handler does not identify its element opcode";
            return false;
        }
        if (load)
        {
            var arrayIndex = FindArrayIndex(state);
            if (arrayIndex < 0)
            {
                reason = $"array element load needs an object array followed by an Int32 index (stack: {string.Join(',', state)})";
                return false;
            }
            state.RemoveAt(arrayIndex + 1);
            state[arrayIndex] = elementKind;
            return true;
        }
        var storeIndex = FindArrayStore(state, elementKind);
        if (storeIndex < 0)
        {
            reason = $"array element store needs an object array, Int32 index, and {elementKind} value (stack: {string.Join(',', state)})";
            return false;
        }
        state.RemoveRange(storeIndex, 3);
        return true;
    }

    private static int FindArrayIndex(IReadOnlyList<StackKind> state)
    {
        for (var i = state.Count - 2; i >= 0; i--)
            if (state[i] == StackKind.Object && state[i + 1] == StackKind.Int32)
                return i;
        return -1;
    }

    private static int FindArrayStore(IReadOnlyList<StackKind> state, StackKind elementKind)
    {
        for (var i = state.Count - 3; i >= 0; i--)
            if (state[i] == StackKind.Object && state[i + 1] == StackKind.Int32 && state[i + 2] == elementKind)
                return i;
        return -1;
    }

    private static Instruction? FindArrayElementInstruction(Handler handler, bool load) =>
        handler.Body.FirstOrDefault(instruction =>
            load
                ? instruction.OpCode.Code is Code.Ldelem_I1 or Code.Ldelem_U1 or Code.Ldelem_I2 or Code.Ldelem_U2 or Code.Ldelem_I4 or Code.Ldelem_U4 or Code.Ldelem_I8 or Code.Ldelem_I or Code.Ldelem_R4 or Code.Ldelem_R8 or Code.Ldelem_Ref or Code.Ldelem
                : instruction.OpCode.Code is Code.Stelem_I1 or Code.Stelem_I2 or Code.Stelem_I4 or Code.Stelem_I8 or Code.Stelem_I or Code.Stelem_R4 or Code.Stelem_R8 or Code.Stelem_Ref or Code.Stelem
        );

    private static bool TryGetArrayElementStackKind(Instruction access, bool load, out StackKind kind)
    {
        kind = access.OpCode.Code switch
        {
            Code.Ldelem_I1 or Code.Ldelem_U1 or Code.Ldelem_I2 or Code.Ldelem_U2 or Code.Ldelem_I4 or Code.Ldelem_U4 or Code.Stelem_I1 or Code.Stelem_I2 or Code.Stelem_I4 => StackKind.Int32,
            Code.Ldelem_I8 or Code.Ldelem_I or Code.Stelem_I8 or Code.Stelem_I => StackKind.Int64,
            Code.Ldelem_R4 or Code.Stelem_R4 => StackKind.Float32,
            Code.Ldelem_R8 or Code.Stelem_R8 => StackKind.Float64,
            Code.Ldelem_Ref or Code.Stelem_Ref => StackKind.Object,
            _ => StackKind.Int32,
        };
        if (access.OpCode.Code is Code.Ldelem or Code.Stelem)
            return access.Operand is ITypeDefOrRef elementType && TryGetStackKind(elementType.ToTypeSig(), out kind);
        if (access.OpCode.Code is Code.Ldelem_I or Code.Stelem_I)
            kind = StackKind.NativeInt;
        return load
            ? access.OpCode.Code is Code.Ldelem_I1 or Code.Ldelem_U1 or Code.Ldelem_I2 or Code.Ldelem_U2 or Code.Ldelem_I4 or Code.Ldelem_U4 or Code.Ldelem_I8 or Code.Ldelem_I or Code.Ldelem_R4 or Code.Ldelem_R8 or Code.Ldelem_Ref
            : access.OpCode.Code is Code.Stelem_I1 or Code.Stelem_I2 or Code.Stelem_I4 or Code.Stelem_I8 or Code.Stelem_I or Code.Stelem_R4 or Code.Stelem_R8 or Code.Stelem_Ref;
    }

    private static bool EmitLoadToken(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        var token = context.Vm.Handler.Body.FirstOrDefault(instruction => instruction.OpCode.Code == Code.Ldtoken)?.Operand;
        var boxedType = context.Vm.Handler.Body.FirstOrDefault(instruction => instruction.OpCode.Code == Code.Box)?.Operand as ITypeDefOrRef;
        if (token is null || boxedType is null)
        {
            reason = "runtime handle handler does not identify its token and boxed handle type";
            return false;
        }
        context.Instructions.Add(new Instruction(OpCodes.Ldtoken, token));
        context.Instructions.Add(Instruction.Create(OpCodes.Box, boxedType));
        context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(context.Depth, StackKind.Object)));
        return true;
    }

    private static bool ApplyLoadToken(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        state.Add(StackKind.Object);
        return true;
    }

    private static bool EmitLoadElementI4(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (context.Depth < 2 || context.State[^2] != StackKind.Object || context.State[^1] != StackKind.Int32)
        {
            reason = $"integer array element load needs an object array and integer index (stack: {string.Join(",", context.State)})";
            return false;
        }
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 2, StackKind.Object)));
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 1, StackKind.Int32)));
        context.Instructions.Add(Instruction.Create(OpCodes.Ldelem_I4));
        context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(context.Depth - 2, StackKind.Int32)));
        return true;
    }

    private static bool ApplyLoadElementI4(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (state.Count < 2 || state[^2] != StackKind.Object || state[^1] != StackKind.Int32)
        {
            reason = $"integer array element load needs an object array and integer index (stack: {string.Join(",", state)})";
            return false;
        }
        state.RemoveAt(state.Count - 1);
        state[^1] = StackKind.Int32;
        return true;
    }

    private static bool EmitStoreElementI4(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (context.Depth < 3 || context.State[^3] != StackKind.Object || context.State[^2] != StackKind.Int32 || context.State[^1] != StackKind.Int32)
        {
            reason = $"integer array store needs an object array, integer index, and integer value (stack: {string.Join(",", context.State)})";
            return false;
        }
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 3, StackKind.Object)));
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 2, StackKind.Int32)));
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 1, StackKind.Int32)));
        context.Instructions.Add(Instruction.Create(OpCodes.Stelem_I4));
        return true;
    }

    private static bool ApplyStoreElementI4(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (state.Count < 3 || state[^3] != StackKind.Object || state[^2] != StackKind.Int32 || state[^1] != StackKind.Int32)
        {
            reason = $"integer array store needs an object array, integer index, and integer value (stack: {string.Join(",", state)})";
            return false;
        }
        state.RemoveRange(state.Count - 3, 3);
        return true;
    }

    private static bool EmitArrayLength(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (context.Depth == 0 || context.State[^1] != StackKind.Object)
        {
            reason = "array length needs an array reference";
            return false;
        }
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 1, StackKind.Object)));
        context.Instructions.Add(Instruction.Create(OpCodes.Ldlen));
        context.Instructions.Add(Instruction.Create(OpCodes.Conv_I4));
        context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(context.Depth - 1, StackKind.Int32)));
        return true;
    }

    private static bool ApplyArrayLength(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (state.Count == 0 || state[^1] != StackKind.Object)
        {
            reason = "array length needs an array reference";
            return false;
        }
        state[^1] = StackKind.Int32;
        return true;
    }

    private static bool EmitLoadElementR8(VmEmissionContext context, out string reason)
    {
        reason = string.Empty;
        if (context.Depth < 2 || context.State[^2] != StackKind.Object || context.State[^1] != StackKind.Int32)
        {
            reason = $"double array element load needs an object array and integer index (stack: {string.Join(",", context.State)})";
            return false;
        }
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 2, StackKind.Object)));
        context.Instructions.Add(Instruction.Create(OpCodes.Ldloc, context.StackLocal(context.Depth - 1, StackKind.Int32)));
        context.Instructions.Add(Instruction.Create(OpCodes.Ldelem_R8));
        context.Instructions.Add(Instruction.Create(OpCodes.Stloc, context.StackLocal(context.Depth - 2, StackKind.Float64)));
        return true;
    }

    private static bool ApplyLoadElementR8(List<StackKind> state, out string reason)
    {
        reason = string.Empty;
        if (state.Count < 2 || state[^2] != StackKind.Object || state[^1] != StackKind.Int32)
        {
            reason = $"double array element load needs an object array and integer index (stack: {string.Join(",", state)})";
            return false;
        }
        state.RemoveAt(state.Count - 1);
        state[^1] = StackKind.Float64;
        return true;
    }
}
