using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;

namespace Sfm.Tools.Services.Polish.Verification;

internal sealed class IlRenameMapping
{
    private readonly IReadOnlyList<AuthorizedParameterRename> _authorizedParamRenames;
    private readonly IReadOnlyList<AuthorizedLiftedLocalRename> _authorizedLiftedRenames;
    private readonly IReadOnlyList<AuthorizedPrivateMemberRename> _authorizedPrivateMemberRenames;
    private readonly IReadOnlySet<string> _targetTypeFullNames;
    private readonly Dictionary<string, TypeDefinition> _beforeToAfterType;
    private readonly List<KeyValuePair<string, string>> _typeBackMapOrdered;
    private readonly Dictionary<string, string> _fieldBackMap = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _methodBackMap = new(StringComparer.Ordinal);

    public IlRenameMapping(
        Dictionary<string, TypeDefinition> beforeTypes,
        Dictionary<string, TypeDefinition> afterTypes,
        IReadOnlyList<AuthorizedParameterRename> authorizedParamRenames,
        IReadOnlyList<AuthorizedLiftedLocalRename> authorizedLiftedRenames,
        IReadOnlySet<string> targetTypeFullNames,
        IReadOnlyList<AuthorizedPrivateMemberRename> authorizedPrivateMemberRenames)
    {
        _authorizedParamRenames = authorizedParamRenames;
        _authorizedLiftedRenames = authorizedLiftedRenames;
        _targetTypeFullNames = targetTypeFullNames;
        _authorizedPrivateMemberRenames = authorizedPrivateMemberRenames;

        var (beforeToAfter, typeBackMap) = MatchModuleTypes(
            beforeTypes,
            afterTypes,
            authorizedPrivateMemberRenames,
            targetTypeFullNames);
        _beforeToAfterType = beforeToAfter;
        _typeBackMapOrdered = typeBackMap
            .OrderByDescending(kv => kv.Key.Length)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .ToList();
    }

    public bool HasAuthorizedPrivateMemberRenames => _authorizedPrivateMemberRenames.Count > 0;

    public bool TryGetAfterType(string beforeTypeName, out TypeDefinition afterType) =>
        _beforeToAfterType.TryGetValue(beforeTypeName, out afterType!);

    public bool ContainsBeforeType(string beforeTypeName) =>
        _beforeToAfterType.ContainsKey(beforeTypeName);

    public HashSet<string> GetMatchedAfterTypeNames() =>
        new(_beforeToAfterType.Values.Select(t => t.FullName), StringComparer.Ordinal);

    public bool IsTargetOrNestedInTarget(string typeFullName) =>
        IsTargetOrNestedInTarget(typeFullName, _targetTypeFullNames);

    public string NormalizeTypeText(string text)
    {
        if (string.IsNullOrEmpty(text) || _typeBackMapOrdered.Count == 0)
            return text;

        var result = text;
        foreach (var (afterName, beforeName) in _typeBackMapOrdered)
        {
            if (result.Contains(afterName, StringComparison.Ordinal))
                result = result.Replace(afterName, beforeName, StringComparison.Ordinal);
        }

        return result;
    }

    public bool TryAuthorizeFieldRename(
        TypeDefinition bt,
        TypeDefinition at,
        FieldDefinition bf,
        FieldDefinition af,
        string beforeName,
        string afterName)
    {
        var inTarget = IsTargetOrNestedInTarget(bt.FullName);
        var isCompilerGenInTarget = IsCompilerGenerated(bt) && IsCompilerGenerated(at) && inTarget;

        if (isCompilerGenInTarget && IsAuthorizedLiftedFieldRename(bt.FullName, beforeName, afterName))
        {
            _fieldBackMap[$"{bt.FullName}::{afterName}"] = $"{bt.FullName}::{beforeName}";
            return true;
        }

        if (inTarget && bf.IsPrivate && af.IsPrivate && IsAuthorizedPrivateFieldRename(bt.FullName, beforeName, afterName))
        {
            _fieldBackMap[$"{bt.FullName}::{afterName}"] = $"{bt.FullName}::{beforeName}";
            return true;
        }

        return false;
    }

    public void RegisterAuthorizedMethodRenames(TypeDefinition bt, TypeDefinition at)
    {
        if (bt.Methods.Count != at.Methods.Count)
            return;

        if (!IsTargetOrNestedInTarget(bt.FullName))
            return;

        var isCompilerGenType = IsCompilerGenerated(bt) && IsCompilerGenerated(at);
        for (var m = 0; m < bt.Methods.Count; m++)
        {
            var bm = bt.Methods[m];
            var am = at.Methods[m];
            var bName = bm.Name?.Value ?? "";
            var aName = am.Name?.Value ?? "";
            if (string.Equals(bName, aName, StringComparison.Ordinal))
                continue;

            if (bm.GenericParameters.Count != am.GenericParameters.Count)
                continue;

            var bSig = bm.Signature?.ToString() ?? "";
            var aSig = NormalizeTypeText(am.Signature?.ToString() ?? "");
            if (!string.Equals(bSig, aSig, StringComparison.Ordinal))
                continue;

            var allowed = bm.IsPrivate && am.IsPrivate &&
                          IsAuthorizedPrivateMethodRename(bt.FullName, bm, aName);

            if (!allowed && (isCompilerGenType || (IsCompilerGenerated(bm) && IsCompilerGenerated(am))))
            {
                allowed = IsAuthorizedCompilerGeneratedMethodRename(bt.FullName, bName, aName);
            }

            if (allowed)
                _methodBackMap[FormatMethodMapKey(bt.FullName, aName, am.GenericParameters.Count, aSig)] = bName;
        }
    }

    public bool IsAuthorizedParameterRename(
        TypeDefinition bt,
        MethodDefinition bm,
        int ordinal,
        string beforeName,
        string afterName)
    {
        var methodName = bm.Name?.Value ?? "";
        var paramCount = bm.Parameters.Count;

        var allowed = _authorizedParamRenames.Any(r =>
            string.Equals(r.ContainingTypeFullName, bt.FullName, StringComparison.Ordinal) &&
            string.Equals(r.MethodName, methodName, StringComparison.Ordinal) &&
            r.ParameterCount == paramCount &&
            r.ParameterOrdinal == ordinal &&
            string.Equals(r.OldName, beforeName, StringComparison.Ordinal) &&
            string.Equals(r.NewName, afterName, StringComparison.Ordinal));

        if (!allowed && (IsCompilerGenerated(bm) || IsCompilerGenerated(bt)) && IsTargetOrNestedInTarget(bt.FullName))
        {
            allowed = _authorizedParamRenames.Any(r =>
                IsSameOrEnclosingType(r.ContainingTypeFullName, bt.FullName) &&
                string.Equals(r.OldName, beforeName, StringComparison.Ordinal) &&
                string.Equals(r.NewName, afterName, StringComparison.Ordinal));
        }

        return allowed;
    }

    public string FormatNormalizedMethodKey(string beforeTypeFullName, MethodDefinition afterMethod)
    {
        var aName = afterMethod.Name?.Value ?? "";
        var aSig = NormalizeTypeText(afterMethod.Signature?.ToString() ?? "");
        var arity = afterMethod.GenericParameters.Count;
        if (_methodBackMap.TryGetValue(FormatMethodMapKey(beforeTypeFullName, aName, arity, aSig), out var mappedName))
            aName = mappedName;
        return $"{aName}`{arity}{aSig}";
    }

    public string ResolveMappedFieldKey(IFieldDescriptor field, string normalizedDeclType, string name)
    {
        var key = $"{normalizedDeclType}::{name}";
        if (_fieldBackMap.TryGetValue(key, out var mapped))
            return mapped;

        if (field.DeclaringType is TypeSpecification { Signature: GenericInstanceTypeSignature genInst, } &&
            genInst.GenericType.FullName is { Length: > 0 } rawGenericDef)
        {
            var genericDefFullName = NormalizeTypeText(rawGenericDef);
            if (_fieldBackMap.TryGetValue($"{genericDefFullName}::{name}", out var genericMapped))
            {
                var sep = genericMapped.LastIndexOf("::", StringComparison.Ordinal);
                var mappedName = sep >= 0 ? genericMapped[(sep + 2)..] : genericMapped;
                return $"{normalizedDeclType}::{mappedName}";
            }
        }

        return key;
    }

    public string ResolveMappedMethodName(
        ITypeDescriptor? declaringType,
        string normalizedDeclType,
        string name,
        int genericArity,
        string normalizedSig)
    {
        if (_methodBackMap.Count == 0)
            return name;

        var key = FormatMethodMapKey(normalizedDeclType, name, genericArity, normalizedSig);
        if (_methodBackMap.TryGetValue(key, out var mapped))
            return mapped;

        if (declaringType is TypeSpecification { Signature: GenericInstanceTypeSignature genInst, } &&
            genInst.GenericType.FullName is { Length: > 0 } rawGenericDef)
        {
            var genericDefFullName = NormalizeTypeText(rawGenericDef);
            var genericKey = FormatMethodMapKey(genericDefFullName, name, genericArity, normalizedSig);
            if (_methodBackMap.TryGetValue(genericKey, out var genericMapped))
                return genericMapped;
        }

        return name;
    }

    private static (Dictionary<string, TypeDefinition> BeforeToAfter, Dictionary<string, string> TypeBackMap)
        MatchModuleTypes(
            Dictionary<string, TypeDefinition> beforeTypes,
            Dictionary<string, TypeDefinition> afterTypes,
            IReadOnlyList<AuthorizedPrivateMemberRename> authorizedPrivateMemberRenames,
            IReadOnlySet<string> targetTypeFullNames)
    {
        var beforeToAfter = new Dictionary<string, TypeDefinition>(StringComparer.Ordinal);
        var typeBackMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var methodRenames = authorizedPrivateMemberRenames
            .Where(r => string.Equals(r.Kind, "method", StringComparison.Ordinal))
            .ToList();

        foreach (var (beforeName, bt) in beforeTypes)
        {
            if (afterTypes.TryGetValue(beforeName, out var exactAt))
            {
                beforeToAfter[beforeName] = exactAt;
                continue;
            }

            if (methodRenames.Count == 0 ||
                !IsCompilerGenerated(bt) ||
                !IsTargetOrNestedInTarget(beforeName, targetTypeFullNames))
            {
                continue;
            }

            foreach (var r in methodRenames)
            {
                var prefix = $"{r.ContainingTypeFullName}+";
                if (!beforeName.StartsWith(prefix, StringComparison.Ordinal))
                    continue;

                var suffix = beforeName[prefix.Length..];
                var oldToken = $"<{r.OldName}>";
                var idx = suffix.IndexOf(oldToken, StringComparison.Ordinal);
                if (idx < 0)
                    continue;

                var afterSuffix = $"{suffix[..idx]}<{r.NewName}>{suffix[(idx + oldToken.Length)..]}";
                var candidateAfterName = $"{prefix}{afterSuffix}";
                if (afterTypes.TryGetValue(candidateAfterName, out var mappedAt) && IsCompilerGenerated(mappedAt))
                {
                    beforeToAfter[beforeName] = mappedAt;
                    typeBackMap[candidateAfterName] = beforeName;
                    break;
                }
            }
        }

        return (beforeToAfter, typeBackMap);
    }

    private bool IsAuthorizedPrivateFieldRename(string typeFullName, string beforeName, string afterName)
    {
        foreach (var r in _authorizedPrivateMemberRenames)
        {
            if (string.Equals(r.Kind, "field", StringComparison.Ordinal) &&
                string.Equals(r.ContainingTypeFullName, typeFullName, StringComparison.Ordinal) &&
                string.Equals(r.OldName, beforeName, StringComparison.Ordinal) &&
                string.Equals(r.NewName, afterName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsAuthorizedPrivateMethodRename(string typeFullName, MethodDefinition beforeMethod, string afterName)
    {
        var beforeName = beforeMethod.Name?.Value ?? "";
        var paramCount = beforeMethod.Parameters.Count;
        var genericArity = beforeMethod.GenericParameters.Count;

        foreach (var r in _authorizedPrivateMemberRenames)
        {
            if (string.Equals(r.Kind, "method", StringComparison.Ordinal) &&
                string.Equals(r.ContainingTypeFullName, typeFullName, StringComparison.Ordinal) &&
                string.Equals(r.OldName, beforeName, StringComparison.Ordinal) &&
                string.Equals(r.NewName, afterName, StringComparison.Ordinal) &&
                r.ParameterCount == paramCount &&
                r.GenericArity == genericArity)
            {
                return true;
            }
        }

        return false;
    }

    private bool IsAuthorizedCompilerGeneratedMethodRename(string typeFullName, string beforeName, string afterName)
    {
        foreach (var r in _authorizedPrivateMemberRenames)
        {
            if (!string.Equals(r.Kind, "method", StringComparison.Ordinal))
                continue;
            if (!IsSameOrEnclosingType(r.ContainingTypeFullName, typeFullName))
                continue;

            var oldPrefix = $"<{r.OldName}>";
            if (!beforeName.StartsWith(oldPrefix, StringComparison.Ordinal))
                continue;

            var suffix = beforeName[oldPrefix.Length..];
            if ((suffix.StartsWith("b__", StringComparison.Ordinal) ||
                 suffix.StartsWith("g__", StringComparison.Ordinal)) &&
                string.Equals(afterName, $"<{r.NewName}>{suffix}", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsAuthorizedLiftedFieldRename(string compilerGenTypeFullName, string beforeName, string afterName)
    {
        foreach (var r in _authorizedLiftedRenames)
        {
            if (!IsSameOrEnclosingType(r.EnclosingTypeFullName, compilerGenTypeFullName))
                continue;

            if (string.Equals(beforeName, r.OldName, StringComparison.Ordinal) &&
                string.Equals(afterName, r.NewName, StringComparison.Ordinal))
            {
                return true;
            }

            if (string.Equals(beforeName, $"<>3__{r.OldName}", StringComparison.Ordinal) &&
                string.Equals(afterName, $"<>3__{r.NewName}", StringComparison.Ordinal))
            {
                return true;
            }

            if (string.Equals(beforeName, $"<{r.OldName}>P", StringComparison.Ordinal) &&
                string.Equals(afterName, $"<{r.NewName}>P", StringComparison.Ordinal))
            {
                return true;
            }

            var oldPrefix = $"<{r.OldName}>5__";
            if (beforeName.StartsWith(oldPrefix, StringComparison.Ordinal))
            {
                var suffix = beforeName[oldPrefix.Length..];
                if (string.Equals(afterName, $"<{r.NewName}>5__{suffix}", StringComparison.Ordinal))
                    return true;
            }
        }

        return false;
    }

    private static string FormatMethodMapKey(string typeFullName, string methodName, int genericArity, string normalizedSig) =>
        $"{typeFullName}::{methodName}`{genericArity}{normalizedSig}";

    private static bool IsTargetOrNestedInTarget(string typeFullName, IReadOnlySet<string> targetTypes)
    {
        foreach (var target in targetTypes)
        {
            if (IsSameOrEnclosingType(target, typeFullName))
                return true;
        }

        return false;
    }

    private static bool IsSameOrEnclosingType(string enclosingFullName, string candidateFullName) =>
        string.Equals(candidateFullName, enclosingFullName, StringComparison.Ordinal) ||
        candidateFullName.StartsWith($"{enclosingFullName}+", StringComparison.Ordinal);

    private static bool IsCompilerGenerated(IHasCustomAttribute target) =>
        target.CustomAttributes.Any(ca =>
            string.Equals(ca.Constructor?.DeclaringType?.FullName,
                "System.Runtime.CompilerServices.CompilerGeneratedAttribute", StringComparison.Ordinal));
}
