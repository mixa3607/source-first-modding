using AsmResolver.DotNet;
using AsmResolver.DotNet.Code.Cil;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Cil;
using AsmResolver.PE.DotNet.Metadata.Tables;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Mono;

public sealed record MonoCalleeFact(
    string TypeFull,
    string MethodName,
    bool IsPrivateScopeOrObfuscatedHelper);

public sealed record MonoFieldAccessFact(
    string DeclaringTypeFull,
    string LogicalName,
    bool IsBackingField,
    bool IsStatic,
    bool IsWrite,
    bool IsRead);

public sealed record MonoFloatConstFact(
    double Value,
    int NBytes);

public sealed record MonoMethodFacts(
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

public sealed record MonoTypeFacts(
    string FullType,
    TypeDefinition TargetType,
    bool TargetUsesUnsafe,
    Dictionary<string, long> MethodSizes,
    HashSet<string> PureNoopMethods,
    HashSet<string> ObservedExceptions,
    List<MonoMethodFacts> Methods);

public interface IMonoCilFactExtractor
{
    MonoTypeFacts Extract(string managedDir, string assembly, string fullType);
}

public sealed class MonoCilFactExtractor(IReferenceModuleLoader moduleLoader) : IMonoCilFactExtractor
{
    private readonly IReferenceModuleLoader _moduleLoader = moduleLoader;

    public MonoTypeFacts Extract(string managedDir, string assembly, string fullType)
    {
        var dllPath = Path.Combine(managedDir, $"{assembly}.dll");
        if (!File.Exists(dllPath))
            throw new FileNotFoundException($"Missing Mono assembly '{assembly}.dll' under '{managedDir}'.", dllPath);

        var module = _moduleLoader.Load(dllPath);
        var metadataName = TypeNameHelper.ToMetadataName(fullType);
        var targetType = _moduleLoader.FindType(module, metadataName)
            ?? throw new InvalidDataException($"Type '{fullType}' not found in '{dllPath}'.");

        var methodSizes = new Dictionary<string, long>(StringComparer.Ordinal);
        var allNoopCandidates = new Dictionary<string, bool>(StringComparer.Ordinal);
        var observedExceptions = new HashSet<string>(StringComparer.Ordinal);
        var methods = new List<MonoMethodFacts>();
        var targetUsesUnsafe = ReferenceModuleLoader.TypeUsesUnsafe(targetType);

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
        var declaringFull = ReferenceModuleLoader.FormatDotFullName(type);

        foreach (var method in type.Methods)
        {
            if (MonoProxyResolver.IsPrivateScope(method))
                continue;

            var name = method.Name?.Value ?? "";
            var paramCount = method.Parameters.Count;
            var isCompilerGenMethod = isCompilerGenOwner || name.Contains('<') || name.Contains('>');

            if (method.CilMethodBody is null)
                continue;

            if (ReferenceModuleLoader.MethodUsesUnsafe(method))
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
            if (ReferenceModuleLoader.TypeUsesUnsafe(nested))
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
        if (MonoProxyResolver.TryUnwrapProxy(calleeDesc, out var unwrappedMethod, out var unwrappedField, out var fieldIsWrite))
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

        var declType = ReferenceModuleLoader.FormatDotFullName(calleeDesc.DeclaringType);
        var mName = calleeDesc.Name?.Value ?? "";
        var resolved = MonoProxyResolver.ResolveMethodDefinition(calleeDesc);
        var isPrivateScopeOrObfuscated = (resolved is not null && MonoProxyResolver.IsPrivateScope(resolved)) ||
                                         TypeNameHelper.HasInvisibleFormatChars(declType) ||
                                         !TypeNameHelper.IsValidCSharpMethodName(mName);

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

        var declType = ReferenceModuleLoader.FormatDotFullName(fieldDesc.DeclaringType);
        if (string.IsNullOrEmpty(declType) || declType.Contains('<') || declType.Contains('>'))
            return;

        if (TypeNameHelper.TryExtractBackingPropertyName(rawName, out var propName))
        {
            fieldAccesses.Add(new MonoFieldAccessFact(declType, propName, IsBackingField: true, isStatic, isWrite, isRead));
            return;
        }

        if (rawName.StartsWith('<') || rawName.StartsWith('$') || rawName.StartsWith("CS$<>", StringComparison.Ordinal))
            return;
        if (!TypeNameHelper.IsValidCSharpIdentifier(rawName))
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

    private static bool HasCompilerGeneratedAttribute(IHasCustomAttribute target) =>
        target.CustomAttributes.Any(ca => string.Equals(
            ca.Constructor?.DeclaringType?.FullName,
            "System.Runtime.CompilerServices.CompilerGeneratedAttribute",
            StringComparison.Ordinal));
}
