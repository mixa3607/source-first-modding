using System.Globalization;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Code.Cil;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using AsmResolver.PE.DotNet.Metadata.Tables;

namespace Sfm.Tools.Commands.Reconstruction.Verification;

internal sealed record MonoCalleeFact(
    string TypeFull,
    string MethodName,
    bool IsPrivateScopeOrObfuscatedHelper);

internal sealed record MonoFieldAccessFact(
    string DeclaringTypeFull,
    string LogicalName,
    bool IsBackingField,
    bool IsStatic,
    bool IsWrite,
    bool IsRead);

internal sealed record MonoFloatConstFact(
    double Value,
    int NBytes);

internal sealed record MonoMethodFacts(
    uint MetadataToken,
    string DeclaringFullType,
    string MethodName,
    int ParamCount,
    bool IsStatic,
    bool IsCompilerGeneratedOwner,
    bool IsCompilerGeneratedMethod,
    int IlByteSize,
    bool IsPureNoop,
    IReadOnlyList<MonoCalleeFact> Callees,
    IReadOnlyList<string> Strings,
    IReadOnlyList<MonoFieldAccessFact> FieldAccesses,
    IReadOnlyList<MonoFloatConstFact> FloatConstants,
    int CatchCount,
    IReadOnlySet<string> ObservedExceptions);

internal sealed record MonoTypeFacts(
    string FullType,
    TypeDefinition TargetType,
    bool TargetUsesUnsafe,
    Dictionary<string, long> MethodSizes,
    HashSet<string> PureNoopMethods,
    HashSet<string> ObservedExceptions,
    List<MonoMethodFacts> Methods);

internal static class MonoCilFactExtractor
{
    private const int MaxProxyUnwrapDepth = 4;
    private const int MaxProxyInstructions = 16;

    public static MonoTypeFacts Extract(string managedDir, string assembly, string fullType)
    {
        var dllPath = Path.Combine(managedDir, $"{assembly}.dll");
        if (!File.Exists(dllPath))
            throw new FileNotFoundException($"Missing Mono assembly '{assembly}.dll' under '{managedDir}'.", dllPath);

        var module = AttributeContractVerifier.LoadReferenceModule(dllPath);
        var metadataName = TypeNameHelper.ToMetadataName(fullType);
        var targetType = AttributeContractVerifier.FindType(module, metadataName)
            ?? throw new InvalidDataException($"Type '{fullType}' not found in '{dllPath}'.");

        var methodSizes = new Dictionary<string, long>(StringComparer.Ordinal);
        var allNoopCandidates = new Dictionary<string, bool>(StringComparer.Ordinal);
        var observedExceptions = new HashSet<string>(StringComparer.Ordinal);
        var methods = new List<MonoMethodFacts>();
        var targetUsesUnsafe = TypeUsesUnsafe(targetType);

        CollectTypeMethods(
            targetType,
            isOuterType: true,
            isCompilerGenOwner: false,
            methods,
            methodSizes,
            allNoopCandidates,
            observedExceptions,
            ref targetUsesUnsafe);

        var pureNoops = allNoopCandidates
            .Where(kv => kv.Value)
            .Select(kv => kv.Key)
            .ToHashSet(StringComparer.Ordinal);

        return new MonoTypeFacts(
            fullType,
            targetType,
            targetUsesUnsafe,
            methodSizes,
            pureNoops,
            observedExceptions,
            methods);
    }

    public static bool IsPrivateScope(MethodDefinition method) =>
        (method.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.CompilerControlled;

    public static bool HasInvisibleFormatChars(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;
        foreach (var ch in text)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.Format)
                return true;
        }

        return false;
    }

    public static bool IsValidCSharpIdentifier(string? name) =>
        !string.IsNullOrEmpty(name) &&
        !HasInvisibleFormatChars(name) &&
        Microsoft.CodeAnalysis.CSharp.SyntaxFacts.IsValidIdentifier(name);

    public static bool IsValidCSharpMethodName(string? name)
    {
        if (string.IsNullOrEmpty(name) || HasInvisibleFormatChars(name))
            return false;
        if (name is ".ctor" or ".cctor")
            return true;
        var lastDot = name.LastIndexOf('.');
        var member = lastDot >= 0 ? name[(lastDot + 1)..] : name;
        return Microsoft.CodeAnalysis.CSharp.SyntaxFacts.IsValidIdentifier(member);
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
            var isCandidateProxy = IsPrivateScope(resolved) || HasInvisibleFormatChars(resolved.Name?.Value);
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

    public static string FormatDotFullName(ITypeDescriptor? type)
    {
        if (type is null)
            return "";

        if (type is TypeSpecification spec)
        {
            return spec.Signature switch
            {
                GenericInstanceTypeSignature git => FormatDotFullName(git.GenericType),
                SzArrayTypeSignature arr => FormatDotFullName(arr.BaseType) + "[]",
                ArrayTypeSignature arr => FormatDotFullName(arr.BaseType) + "[]",
                ByReferenceTypeSignature byRef => FormatDotFullName(byRef.BaseType),
                PointerTypeSignature ptr => FormatDotFullName(ptr.BaseType) + "*",
                PinnedTypeSignature pin => FormatDotFullName(pin.BaseType),
                CustomModifierTypeSignature mod => FormatDotFullName(mod.BaseType),
                _ => StripArity(type.FullName),
            };
        }

        if (type.DeclaringType is not null)
            return $"{FormatDotFullName(type.DeclaringType)}.{StripArity(type.Name ?? "")}";

        var ns = type.Namespace;
        var name = StripArity(type.Name ?? "");
        return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
    }

    private static MethodDefinition? ResolveMethodDefinition(IMethodDescriptor descriptor)
    {
        if (descriptor is MethodDefinition direct)
            return direct;
        if (descriptor is MethodSpecification { Method: { } inner, })
            return ResolveMethodDefinition(inner);
        return descriptor.Resolve(descriptor.ContextModule?.RuntimeContext, out var resolved) == ResolutionStatus.Success
            ? resolved
            : null;
    }

    private static string StripArity(string name)
    {
        var tick = name.IndexOf('`');
        return tick >= 0 ? name[..tick] : name;
    }

    private static void CollectTypeMethods(
        TypeDefinition type,
        bool isOuterType,
        bool isCompilerGenOwner,
        List<MonoMethodFacts> methods,
        Dictionary<string, long> methodSizes,
        Dictionary<string, bool> allNoopCandidates,
        HashSet<string> observedExceptions,
        ref bool targetUsesUnsafe)
    {
        var declaringFull = FormatDotFullName(type);

        foreach (var method in type.Methods)
        {
            if (IsPrivateScope(method))
                continue;

            var name = method.Name?.Value ?? "";
            var paramCount = method.Parameters.Count;
            var isCompilerGenMethod = isCompilerGenOwner || name.Contains('<') || name.Contains('>');

            if (method.CilMethodBody is null)
                continue;

            if (MethodUsesUnsafe(method))
                targetUsesUnsafe = true;

            var body = method.CilMethodBody;
            var ilSize = ComputeIlByteSize(body);
            var isPureNoop = IsPureNoopBody(method, body);

            if (isOuterType && !isCompilerGenMethod)
            {
                var key = $"{name}/{paramCount}";
                methodSizes[key] = methodSizes.TryGetValue(key, out var prev) ? Math.Min(prev, ilSize) : ilSize;

                if (name is not (".ctor" or ".cctor"))
                {
                    allNoopCandidates[key] = allNoopCandidates.TryGetValue(key, out var prevNoop)
                        ? (prevNoop && isPureNoop)
                        : isPureNoop;
                }
                else
                {
                    allNoopCandidates[key] = false;
                }
            }

            var facts = ExtractMethodFacts(method, body, declaringFull, ilSize, isPureNoop,
                isCompilerGenOwner, isCompilerGenMethod);
            methods.Add(facts);
            observedExceptions.UnionWith(facts.ObservedExceptions);
        }

        foreach (var nested in type.NestedTypes)
        {
            var nestedName = nested.Name?.Value ?? "";
            var nestedIsCompilerGen = isCompilerGenOwner ||
                                      nestedName.Contains('<') ||
                                      nestedName.Contains('>') ||
                                      HasCompilerGeneratedAttribute(nested);
            if (TypeUsesUnsafe(nested))
                targetUsesUnsafe = true;

            CollectTypeMethods(
                nested,
                isOuterType: false,
                isCompilerGenOwner: nestedIsCompilerGen,
                methods,
                methodSizes,
                allNoopCandidates,
                observedExceptions,
                ref targetUsesUnsafe);
        }
    }

    private static MonoMethodFacts ExtractMethodFacts(
        MethodDefinition method,
        CilMethodBody body,
        string declaringFull,
        int ilSize,
        bool isPureNoop,
        bool isCompilerGenOwner,
        bool isCompilerGenMethod)
    {
        var callees = new List<MonoCalleeFact>();
        var strings = new List<string>();
        var fieldAccesses = new List<MonoFieldAccessFact>();
        var floatConstants = new List<MonoFloatConstFact>();
        var observedExceptions = new HashSet<string>(StringComparer.Ordinal);

        foreach (var ins in body.Instructions)
        {
            switch (ins.OpCode.Code)
            {
                case CilCode.Call:
                case CilCode.Callvirt:
                case CilCode.Newobj:
                case CilCode.Ldftn:
                case CilCode.Ldvirtftn:
                    if (ins.Operand is IMethodDescriptor calleeDesc)
                        RecordCallee(calleeDesc, ins.OpCode.Code == CilCode.Newobj, callees, fieldAccesses, observedExceptions);
                    break;

                case CilCode.Ldstr:
                    if (ins.Operand is string { Length: > 0, } s)
                        strings.Add(s);
                    break;

                case CilCode.Ldfld:
                case CilCode.Ldflda:
                case CilCode.Ldsfld:
                case CilCode.Ldsflda:
                    if (ins.Operand is IFieldDescriptor readField)
                    {
                        var isStatic = ins.OpCode.Code is CilCode.Ldsfld or CilCode.Ldsflda;
                        // Taking a field's address (ldflda/ldsflda) is commonly emitted just to read struct
                        // members (e.g. vec.x) or invoke non-mutating struct methods; only stfld/stsfld is a guaranteed write.
                        RecordFieldAccess(readField, isStatic, isWrite: false, isRead: true, fieldAccesses);
                    }

                    break;

                case CilCode.Stfld:
                case CilCode.Stsfld:
                    if (ins.Operand is IFieldDescriptor writeField)
                    {
                        var isStatic = ins.OpCode.Code == CilCode.Stsfld;
                        RecordFieldAccess(writeField, isStatic, isWrite: true, isRead: false, fieldAccesses);
                    }

                    break;

                case CilCode.Ldc_R4:
                    if (ins.Operand is float f)
                        floatConstants.Add(new MonoFloatConstFact(f, 4));
                    break;

                case CilCode.Ldc_R8:
                    if (ins.Operand is double d)
                        floatConstants.Add(new MonoFloatConstFact(d, 8));
                    break;
            }
        }

        var catchCount = body.ExceptionHandlers.Count(eh =>
            eh.HandlerType is CilExceptionHandlerType.Exception or CilExceptionHandlerType.Filter);

        return new MonoMethodFacts(
            MetadataToken: method.MetadataToken.ToUInt32(),
            DeclaringFullType: declaringFull,
            MethodName: method.Name?.Value ?? "",
            ParamCount: method.Parameters.Count,
            IsStatic: method.IsStatic,
            IsCompilerGeneratedOwner: isCompilerGenOwner,
            IsCompilerGeneratedMethod: isCompilerGenMethod,
            IlByteSize: ilSize,
            IsPureNoop: isPureNoop,
            Callees: callees,
            Strings: strings,
            FieldAccesses: fieldAccesses,
            FloatConstants: floatConstants,
            CatchCount: catchCount,
            ObservedExceptions: observedExceptions);
    }

    private static void RecordCallee(
        IMethodDescriptor calleeDesc,
        bool isNewObj,
        List<MonoCalleeFact> callees,
        List<MonoFieldAccessFact> fieldAccesses,
        HashSet<string> observedExceptions)
    {
        if (TryUnwrapProxy(calleeDesc, out var unwrappedMethod, out var unwrappedField, out var fieldIsWrite))
        {
            if (unwrappedField is not null)
            {
                var isStatic = !(unwrappedField.Signature?.HasThis ?? true);
                RecordFieldAccess(unwrappedField, isStatic, isWrite: fieldIsWrite, isRead: !fieldIsWrite, fieldAccesses);
                return;
            }

            if (unwrappedMethod is not null)
                calleeDesc = unwrappedMethod;
        }

        var declType = FormatDotFullName(calleeDesc.DeclaringType);
        var mName = calleeDesc.Name?.Value ?? "";
        var resolved = ResolveMethodDefinition(calleeDesc);
        var isPrivateScopeOrObfuscated = (resolved is not null && IsPrivateScope(resolved)) ||
                                         HasInvisibleFormatChars(declType) ||
                                         !IsValidCSharpMethodName(mName);

        if ((isNewObj || mName == ".ctor") && !string.IsNullOrEmpty(declType))
        {
            var dot = declType.LastIndexOf('.');
            var simpleName = dot >= 0 ? declType[(dot + 1)..] : declType;
            if (simpleName.EndsWith("Exception", StringComparison.Ordinal))
                observedExceptions.Add(simpleName);
        }

        callees.Add(new MonoCalleeFact(declType, mName, isPrivateScopeOrObfuscated));
    }

    private static void RecordFieldAccess(
        IFieldDescriptor fieldDesc,
        bool isStatic,
        bool isWrite,
        bool isRead,
        List<MonoFieldAccessFact> fieldAccesses)
    {
        var rawName = fieldDesc.Name?.Value ?? "";
        if (string.IsNullOrEmpty(rawName))
            return;

        var declType = FormatDotFullName(fieldDesc.DeclaringType);
        if (string.IsNullOrEmpty(declType) || declType.Contains('<') || declType.Contains('>'))
            return;

        if (TypeNameHelper.TryExtractBackingPropertyName(rawName, out var propName))
        {
            fieldAccesses.Add(new MonoFieldAccessFact(declType, propName, IsBackingField: true, isStatic, isWrite, isRead));
            return;
        }

        if (rawName.StartsWith('<') || rawName.StartsWith('$') || rawName.StartsWith("CS$<>", StringComparison.Ordinal))
            return;
        if (!IsValidCSharpIdentifier(rawName))
            return;

        fieldAccesses.Add(new MonoFieldAccessFact(declType, rawName, IsBackingField: false, isStatic, isWrite, isRead));
    }

    private static int ComputeIlByteSize(CilMethodBody body)
    {
        var size = 0;
        foreach (var ins in body.Instructions)
            size += ins.Size;
        return size;
    }

    private static bool IsPureNoopBody(MethodDefinition method, CilMethodBody body)
    {
        if (method.Name?.Value is ".ctor" or ".cctor")
            return false;
        if (method.Signature?.ReturnType is not CorLibTypeSignature { ElementType: ElementType.Void, })
            return false;

        var seenRet = false;
        foreach (var ins in body.Instructions)
        {
            if (ins.OpCode.Code == CilCode.Nop)
                continue;
            if (ins.OpCode.Code == CilCode.Ret && !seenRet)
            {
                seenRet = true;
                continue;
            }

            return false;
        }

        return seenRet;
    }

    public static bool TypeTreeUsesUnsafe(TypeDefinition type)
    {
        if (TypeUsesUnsafe(type))
            return true;

        foreach (var nested in type.NestedTypes)
        {
            if (TypeTreeUsesUnsafe(nested))
                return true;
        }

        return false;
    }

    private static bool TypeUsesUnsafe(TypeDefinition type)
    {
        foreach (var f in type.Fields)
        {
            if (SignatureUsesPointer(f.Signature?.FieldType))
                return true;
            if (f.CustomAttributes.Any(ca => string.Equals(ca.Constructor?.DeclaringType?.FullName,
                    "System.Runtime.CompilerServices.FixedBufferAttribute", StringComparison.Ordinal)))
            {
                return true;
            }
        }

        foreach (var m in type.Methods)
        {
            if (MethodUsesUnsafe(m))
                return true;
        }

        return false;
    }

    private static bool MethodUsesUnsafe(MethodDefinition method)
    {
        if (SignatureUsesPointer(method.Signature?.ReturnType))
            return true;
        if (method.Signature is not null)
        {
            foreach (var p in method.Signature.ParameterTypes)
            {
                if (SignatureUsesPointer(p))
                    return true;
            }
        }

        if (method.CilMethodBody is { } body)
        {
            foreach (var local in body.LocalVariables)
            {
                if (SignatureUsesPointer(local.VariableType))
                    return true;
            }

            foreach (var ins in body.Instructions)
            {
                if (ins.OpCode.Code is CilCode.Localloc or CilCode.Cpblk or CilCode.Initblk or CilCode.Sizeof)
                    return true;
            }
        }

        return false;
    }

    private static bool SignatureUsesPointer(TypeSignature? sig)
    {
        while (sig is not null)
        {
            switch (sig)
            {
                case PointerTypeSignature:
                case FunctionPointerTypeSignature:
                    return true;
                case TypeSpecificationSignature spec:
                    sig = spec.BaseType;
                    continue;
                case GenericInstanceTypeSignature git:
                    return git.TypeArguments.Any(SignatureUsesPointer);
                default:
                    return false;
            }
        }

        return false;
    }

    private static bool HasCompilerGeneratedAttribute(IHasCustomAttribute target) =>
        target.CustomAttributes.Any(ca => string.Equals(
            ca.Constructor?.DeclaringType?.FullName,
            "System.Runtime.CompilerServices.CompilerGeneratedAttribute",
            StringComparison.Ordinal));
}
