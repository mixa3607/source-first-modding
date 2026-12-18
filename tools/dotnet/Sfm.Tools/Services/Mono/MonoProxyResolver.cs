using AsmResolver.DotNet;
using AsmResolver.PE.DotNet.Cil;
using AsmResolver.PE.DotNet.Metadata.Tables;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Mono;

public static class MonoProxyResolver
{
    private const int MaxProxyUnwrapDepth = 4;
    private const int MaxProxyInstructions = 16;

    public static bool IsPrivateScope(MethodDefinition method) =>
        (method.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.CompilerControlled;

    public static MethodDefinition? ResolveMethodDefinition(IMethodDescriptor descriptor)
    {
        if (descriptor is MethodDefinition direct)
            return direct;
        if (descriptor is MethodSpecification { Method: { } inner, })
            return ResolveMethodDefinition(inner);
        return descriptor.Resolve(descriptor.ContextModule?.RuntimeContext, out var resolved) == ResolutionStatus.Success
            ? resolved
            : null;
    }

    public static bool TryUnwrapProxy(
        IMethodDescriptor descriptor,
        out IMethodDescriptor? targetMethod,
        out IFieldDescriptor? targetField,
        out bool fieldIsWrite)
    {
        targetMethod = null;
        targetField = null;
        fieldIsWrite = false;

        var current = descriptor;
        var visited = new HashSet<MetadataToken>();

        for (var depth = 0; depth < MaxProxyUnwrapDepth; depth++)
        {
            var resolved = ResolveMethodDefinition(current);
            if (resolved is null || resolved.CilMethodBody is null)
                return depth > 0;

            // Only unwrap PrivateScope (ConfuserEx/obfuscator) or invisible-name tiny forwarding thunks
            var isCandidateProxy = IsPrivateScope(resolved) || TypeNameHelper.HasInvisibleFormatChars(resolved.Name?.Value);
            if (!isCandidateProxy)
                return depth > 0;

            if (!visited.Add(resolved.MetadataToken))
                return depth > 0;

            var instrs = resolved.CilMethodBody.Instructions
                .Where(i => i.OpCode.Code != CilCode.Nop)
                .ToList();
            if (instrs.Count == 0 || instrs.Count > MaxProxyInstructions || instrs[^1].OpCode.Code != CilCode.Ret)
                return depth > 0;

            IMethodDescriptor? singleCall = null;
            IFieldDescriptor? singleField = null;
            var singleFieldWrite = false;
            var complex = false;

            for (var i = 0; i < instrs.Count - 1; i++)
            {
                var ins = instrs[i];
                switch (ins.OpCode.Code)
                {
                    case CilCode.Ldarg:
                    case CilCode.Ldarg_0:
                    case CilCode.Ldarg_1:
                    case CilCode.Ldarg_2:
                    case CilCode.Ldarg_3:
                    case CilCode.Ldarg_S:
                    case CilCode.Ldarga:
                    case CilCode.Ldarga_S:
                    case CilCode.Box:
                    case CilCode.Unbox:
                    case CilCode.Unbox_Any:
                    case CilCode.Castclass:
                    case CilCode.Isinst:
                    case CilCode.Constrained:
                    case CilCode.Tailcall:
                    case CilCode.Volatile:
                        break;

                    case CilCode.Call:
                    case CilCode.Callvirt:
                    case CilCode.Newobj:
                        if (singleCall is not null || singleField is not null || ins.Operand is not IMethodDescriptor nextMethod)
                        {
                            complex = true;
                            break;
                        }

                        singleCall = nextMethod;
                        break;

                    case CilCode.Ldfld:
                    case CilCode.Ldflda:
                    case CilCode.Ldsfld:
                    case CilCode.Ldsflda:
                        if (singleCall is not null || singleField is not null || ins.Operand is not IFieldDescriptor readField)
                        {
                            complex = true;
                            break;
                        }

                        singleField = readField;
                        singleFieldWrite = false;
                        break;

                    case CilCode.Stfld:
                    case CilCode.Stsfld:
                        if (singleCall is not null || singleField is not null || ins.Operand is not IFieldDescriptor writeField)
                        {
                            complex = true;
                            break;
                        }

                        singleField = writeField;
                        singleFieldWrite = true;
                        break;

                    default:
                        complex = true;
                        break;
                }

                if (complex)
                    break;
            }

            if (complex)
                return depth > 0;

            if (singleField is not null)
            {
                targetMethod = null;
                targetField = singleField;
                fieldIsWrite = singleFieldWrite;
                return true;
            }

            if (singleCall is null)
                return depth > 0;

            targetMethod = singleCall;
            current = singleCall;
        }

        return targetMethod is not null;
    }
}
