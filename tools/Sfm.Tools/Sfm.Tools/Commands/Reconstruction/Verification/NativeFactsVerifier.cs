using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.Sqlite;

namespace Sfm.Tools.Commands.Reconstruction.Verification;

internal sealed record IcfAliasRule(
    string Native,
    IReadOnlyList<string> Aliases,
    string? Reason = null);

internal static class NativeFactsVerifier
{
    private const int MaxExtraFactAddresses = 128;

    public static (List<string> Mismatches, List<string> Warnings, List<long> RequestedExtraFactVas) Verify(
        string dbPath,
        string fullType,
        IReadOnlyList<NativeMethodFacts> methods,
        CSharpCompilation compilation,
        SyntaxTree syntaxTree,
        HashSet<long> targetAddresses,
        IReadOnlyList<ExtraMethodFacts>? extraCalleeFacts = null,
        string assembly = "Assembly-CSharp",
        IReadOnlyDictionary<string, HashSet<string>>? icfAliases = null,
        IReadOnlySet<string>? userAssemblies = null)
    {
        var mismatches = new List<string>();
        var warnings = new List<string>();
        var model = compilation.GetSemanticModel(syntaxTree);
        var root = syntaxTree.GetRoot();
        var targetSymbol = compilation.Assembly.GetTypeByMetadataName(TypeNameHelper.ToMetadataName(fullType));

        // Collect all invoked methods / accessed properties / events across the candidate class
        // (class-wide transitive check naturally handles inlined methods such as Update -> OnClickDecide -> Close).
        var strippedFullType = TypeNameHelper.StripGenericArgs(fullType);
        var targetShortName = strippedFullType.Contains('.')
            ? strippedFullType[(strippedFullType.LastIndexOf('.') + 1)..]
            : strippedFullType;
        var shadowedFullName = $"__TargetShadowed.__Shadowed_{targetShortName}";
        var referencedCallees = new HashSet<string>(StringComparer.Ordinal);
        var stringLiterals = new HashSet<string>(StringComparer.Ordinal);
        var calledExternalMethods = new HashSet<(string FullType, string MethodName, int ParamCount)>();

        foreach (var node in root.DescendantNodes())
        {
            switch (node)
            {
                case InvocationExpressionSyntax inv:
                    var isBaseCall = inv.Expression is MemberAccessExpressionSyntax
                    {
                        Expression: BaseExpressionSyntax,
                    };
                    AddSymbolInfo(model.GetSymbolInfo(inv), isBaseCall);
                    break;
                case ObjectCreationExpressionSyntax objCreate:
                    AddSymbolInfo(model.GetSymbolInfo(objCreate));
                    break;
                case ImplicitObjectCreationExpressionSyntax implicitCreate:
                    AddSymbolInfo(model.GetSymbolInfo(implicitCreate));
                    break;
                case ElementAccessExpressionSyntax elemAccess:
                    AddSymbolInfo(model.GetSymbolInfo(elemAccess));
                    break;
                case ElementBindingExpressionSyntax elemBinding:
                    AddSymbolInfo(model.GetSymbolInfo(elemBinding));
                    break;
                case ForEachStatementSyntax forEach:
                    var feInfo = model.GetForEachStatementInfo(forEach);
                    if (feInfo.GetEnumeratorMethod is not null) AddMethodKey(feInfo.GetEnumeratorMethod);
                    if (feInfo.MoveNextMethod is not null) AddMethodKey(feInfo.MoveNextMethod);
                    if (feInfo.CurrentProperty is { GetMethod: { } currentGetter, }) AddMethodKey(currentGetter);
                    if (feInfo.DisposeMethod is not null) AddMethodKey(feInfo.DisposeMethod);
                    break;
                case MemberAccessExpressionSyntax member:
                    AddSymbolInfo(model.GetSymbolInfo(member));
                    break;
                case IdentifierNameSyntax ident:
                    AddSymbolInfo(model.GetSymbolInfo(ident));
                    break;
                case LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.StringLiteralExpression):
                    if (lit.Token.Value is string { Length: > 0, } s)
                        stringLiterals.Add(s);
                    break;
            }
        }

        void AddSymbolInfo(SymbolInfo info, bool isBaseCall = false)
        {
            if (info.Symbol is not null)
            {
                AddSymbol(info.Symbol, isBaseCall);
                return;
            }

            // When target class is shadowed, external methods taking the target type fail overload resolution (CS1503)
            // and appear in CandidateSymbols instead of Symbol.
            foreach (var cand in info.CandidateSymbols)
                AddSymbol(cand, isBaseCall);
        }

        void AddSymbol(ISymbol sym, bool isBaseCall = false)
        {
            switch (sym)
            {
                case IMethodSymbol m:
                    AddMethodKey(m, isBaseCall);
                    break;
                case IPropertySymbol p:
                    if (p.GetMethod is not null) AddMethodKey(p.GetMethod, isBaseCall);
                    if (p.SetMethod is not null) AddMethodKey(p.SetMethod, isBaseCall);
                    break;
                case IEventSymbol ev:
                    if (ev.AddMethod is not null) AddMethodKey(ev.AddMethod, isBaseCall);
                    if (ev.RemoveMethod is not null) AddMethodKey(ev.RemoveMethod, isBaseCall);
                    break;
            }
        }

        void AddMethodKey(IMethodSymbol m, bool isBaseCall = false)
        {
            var tName = NormalizeTypeName(m.ContainingType);
            var isTarget = false;
            if (string.Equals(tName, shadowedFullName, StringComparison.Ordinal))
            {
                tName = strippedFullType;
                isTarget = true;
            }
            else if (tName.StartsWith(shadowedFullName + ".", StringComparison.Ordinal))
            {
                tName = strippedFullType + tName[shadowedFullName.Length..];
                isTarget = true;
            }
            else if (string.Equals(tName, strippedFullType, StringComparison.Ordinal) ||
                     tName.StartsWith(strippedFullType + ".", StringComparison.Ordinal))
            {
                isTarget = true;
            }

            var mName = m.Name;
            referencedCallees.Add($"{tName}.{mName}");
            // Also index without namespace in case IL2CPP / C# nested prefix differs
            var shortType = tName.Contains('.') ? tName[(tName.LastIndexOf('.') + 1)..] : tName;
            referencedCallees.Add($"{shortType}.{mName}");

            if (!isTarget && !string.IsNullOrEmpty(tName) && !string.IsNullOrEmpty(mName))
                calledExternalMethods.Add((tName, mName, m.OriginalDefinition.Parameters.Length));

            // For base.Foo() calls, walk the overridden method chain so IL2CPP-inlined base overrides
            // (e.g. Image.OnEnable -> MaskableGraphic.OnEnable -> Graphic.OnEnable) are recognized
            // as called and expanded in pass 2.
            if (isBaseCall && !isTarget)
            {
                for (var ov = m.OverriddenMethod; ov is not null; ov = ov.OverriddenMethod)
                {
                    var ovType = NormalizeTypeName(ov.ContainingType);
                    if (string.IsNullOrEmpty(ovType) || string.IsNullOrEmpty(ov.Name))
                        continue;
                    referencedCallees.Add($"{ovType}.{ov.Name}");
                    var ovShort = ovType.Contains('.') ? ovType[(ovType.LastIndexOf('.') + 1)..] : ovType;
                    referencedCallees.Add($"{ovShort}.{ov.Name}");
                    calledExternalMethods.Add((ovType, ov.Name, ov.OriginalDefinition.Parameters.Length));
                }
            }
        }

        var inlinedCallees = new HashSet<string>(StringComparer.Ordinal);
        var inlinedStrings = new HashSet<string>(StringComparer.Ordinal);
        if (extraCalleeFacts is not null)
        {
            foreach (var extra in extraCalleeFacts)
            {
                foreach (var rawCallee in extra.Callees)
                {
                    if (NormalizeNativeCallee(rawCallee) is { } norm)
                    {
                        inlinedCallees.Add(norm.FullKey);
                        inlinedCallees.Add(norm.ShortKey);
                    }
                }

                foreach (var str in extra.Strings)
                {
                    if (!string.IsNullOrEmpty(str))
                        inlinedStrings.Add(str);
                }
            }
        }

        using var con = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
        }.ToString());
        con.Open();

        var checkedCallees = new HashSet<string>(StringComparer.Ordinal);
        var checkedStrings = new HashSet<string>(StringComparer.Ordinal);

        foreach (var method in methods)
        {
            var hasInlinedBclThrow = method.Callees.Any(c =>
                c.StartsWith("System.IO.File$$", StringComparison.Ordinal) ||
                c.StartsWith("System.ArgumentException$$", StringComparison.Ordinal) ||
                c.StartsWith("System.ArgumentNullException$$", StringComparison.Ordinal) ||
                c.StartsWith("System.ArgumentOutOfRangeException$$", StringComparison.Ordinal) ||
                c.StartsWith("System.Linq.Error$$", StringComparison.Ordinal) ||
                c.StartsWith("System.ThrowHelper$$", StringComparison.Ordinal) ||
                c.StartsWith("System.Threading.Monitor$$", StringComparison.Ordinal));

            foreach (var rawCallee in method.Callees)
            {
                if (NormalizeNativeCallee(rawCallee) is not { } normalized)
                    continue;
                if (!checkedCallees.Add(normalized.FullKey))
                    continue;

                if (!referencedCallees.Contains(normalized.FullKey) &&
                    !referencedCallees.Contains(normalized.ShortKey) &&
                    !inlinedCallees.Contains(normalized.FullKey) &&
                    !inlinedCallees.Contains(normalized.ShortKey) &&
                    !IsInlinedNonCallableExternalOrPrivate(con, compilation, targetSymbol, strippedFullType,
                        normalized.TypePart, normalized.MethodPart, assembly) &&
                    !IsComdatSatisfied(con, normalized.TypePart, normalized.MethodPart, referencedCallees,
                        inlinedCallees, icfAliases))
                {
                    mismatches.Add($"Missing native call '{normalized.FullKey}' (observed in {method.Name}).");
                }
            }

            foreach (var str in method.Strings)
            {
                if (string.IsNullOrEmpty(str) || !checkedStrings.Add(str))
                    continue;
                if (hasInlinedBclThrow && IsBclInlinedString(str))
                    continue;

                if (!stringLiterals.Contains(str) && !inlinedStrings.Contains(str))
                {
                    mismatches.Add(
                        $"Missing native string literal {JsonSerializer.Serialize(str)} (observed in {method.Name}).");
                }
            }
        }

        SemanticFactVerifier.Verify(
            con,
            fullType,
            targetSymbol,
            methods,
            compilation,
            syntaxTree,
            extraCalleeFacts,
            calledExternalMethods,
            mismatches,
            warnings,
            assembly,
            userAssemblies);

        var requestedExtraVas = extraCalleeFacts is null && mismatches.Count > 0
            ? ResolveCandidateCalledVas(con, calledExternalMethods, targetAddresses)
            : [];
        return (mismatches, warnings, requestedExtraVas);
    }

    private static bool IsBclInlinedString(string s) =>
        s is "path" or "bytes" or "Empty path name is not legal." or "Path cannot be null."
            or "enumType" or "source" or "predicate" or "selector" or "collection" or "match" or "comparison"
            or "Name cannot be null" or "obj" or "start" or "name" or "value" or "index" or "count";

    private static string NormalizeTypeName(INamedTypeSymbol type)
    {
        var ns = type.ContainingNamespace is { IsGlobalNamespace: false, } cns ? cns.ToDisplayString() + "." : "";
        return type.ContainingType is not null
            ? $"{NormalizeTypeName(type.ContainingType)}.{type.Name}"
            : $"{ns}{type.Name}";
    }

    private static List<(long Id, string Image)> ResolveTypeIds(SqliteConnection con, string typePart)
    {
        var results = new List<(long Id, string Image)>();
        var seen = new HashSet<long>();

        void Query(string ns, string name)
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = "SELECT id, image FROM types WHERE namespace = $ns AND name = $name";
            cmd.Parameters.AddWithValue("$ns", ns);
            cmd.Parameters.AddWithValue("$name", name);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var id = reader.GetInt64(0);
                if (seen.Add(id))
                    results.Add((id, reader.GetString(1)));
            }
        }

        // Try top-level and nested splits (e.g. "UniHumanoid.HandPoseModifier.HandPose" ->
        // ("UniHumanoid", "HandPoseModifier.HandPose") and Il2CppDumper's unnamespaced ("", "HandPoseModifier.HandPose")).
        for (var idx = typePart.LastIndexOf('.'); idx >= 0; idx = typePart.LastIndexOf('.', idx - 1))
        {
            var suffix = typePart[(idx + 1)..];
            Query(typePart[..idx], suffix);
            if (suffix.Contains('.'))
                Query("", suffix);
            if (idx == 0)
                break;
        }

        Query("", typePart);
        return results;
    }

    private static INamedTypeSymbol? ResolveTypeSymbol(CSharpCompilation compilation, string typePart)
    {
        if (compilation.GetTypeByMetadataName(typePart) is { } direct)
            return direct;

        // Metadata names use '+' for nested types (e.g. "UnityEngine.Events.UnityEvent+Invokable")
        var candidate = typePart;
        while (candidate.LastIndexOf('.') is >= 0 and var dot)
        {
            candidate = string.Concat(candidate.AsSpan(0, dot), "+", candidate.AsSpan(dot + 1));
            if (compilation.GetTypeByMetadataName(candidate) is { } nested)
                return nested;
        }

        return null;
    }

    private static bool DerivesFrom(INamedTypeSymbol? derived, INamedTypeSymbol baseType)
    {
        for (var current = derived; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, baseType.OriginalDefinition))
                return true;
        }

        return false;
    }

    private static bool IsPubliclyAccessibleType(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.DeclaredAccessibility != Accessibility.Public)
                return false;
        }

        return true;
    }

    private static bool IsInlinedNonCallableExternalOrPrivate(
        SqliteConnection con,
        CSharpCompilation compilation,
        INamedTypeSymbol? targetSymbol,
        string targetFullType,
        string typePart,
        string methodPart,
        string assembly)
    {
        var assemblyImage = $"{assembly}.dll";
        if (string.Equals(typePart, targetFullType, StringComparison.Ordinal) ||
            typePart.StartsWith(targetFullType + ".", StringComparison.Ordinal))
        {
            return false;
        }

        // External assembly types (e.g. UnityEngine.*, TMPro.*, mscorlib): if the type itself is non-public
        // or exposes no accessible overload of methodPart, valid C# cannot call it directly —
        // it only appeared in native code via C++ inlining.
        var extSymbol = ResolveTypeSymbol(compilation, typePart);
        if (extSymbol is not null &&
            !string.Equals(extSymbol.ContainingAssembly?.Name, assembly, StringComparison.OrdinalIgnoreCase))
        {
            if (!IsPubliclyAccessibleType(extSymbol))
                return true;

            var canAccessProtected = DerivesFrom(targetSymbol, extSymbol);
            var hasAccessible = false;
            for (var current = extSymbol; current is not null && !hasAccessible; current = current.BaseType)
            {
                foreach (var m in current.GetMembers(methodPart).OfType<IMethodSymbol>())
                {
                    if (m.DeclaredAccessibility == Accessibility.Public ||
                        (canAccessProtected && m.DeclaredAccessibility is Accessibility.Protected
                            or Accessibility.ProtectedOrInternal))
                    {
                        hasAccessible = true;
                        break;
                    }
                }
            }

            if (!hasAccessible)
                return true;
        }

        var typeRows = ResolveTypeIds(con, typePart);
        if (extSymbol is null && typeRows.Any(r =>
                !string.Equals(r.Image, assemblyImage, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // Different class in target assembly: if every overload in il2cpp.sqlite is private, C# cannot call it directly.
        var sawAny = false;
        foreach (var (typeId, image) in typeRows)
        {
            if (!string.Equals(image, assemblyImage, StringComparison.OrdinalIgnoreCase))
                continue;
            using var cmd = con.CreateCommand();
            cmd.CommandText = """
                              SELECT declaration
                              FROM dump_methods
                              WHERE type_id = $tid
                                AND (declaration LIKE $pat1 OR declaration LIKE $pat2)
                              """;
            cmd.Parameters.AddWithValue("$tid", typeId);
            cmd.Parameters.AddWithValue("$pat1", $"% {methodPart}(%");
            cmd.Parameters.AddWithValue("$pat2", $"% {methodPart}<%");
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                sawAny = true;
                var decl = reader.GetString(0).TrimStart();
                if (!decl.StartsWith("private ", StringComparison.Ordinal))
                    return false;
            }
        }

        return sawAny;
    }

    private static bool IsComdatSatisfied(
        SqliteConnection con,
        string typePart,
        string methodPart,
        HashSet<string> referencedCallees,
        HashSet<string> inlinedCallees,
        IReadOnlyDictionary<string, HashSet<string>>? icfAliases)
    {
        var typeRows = ResolveTypeIds(con, typePart);
        if (typeRows.Count == 0)
            return false;

        var vaHexes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (typeId, _) in typeRows)
        {
            using var vaCmd = con.CreateCommand();
            vaCmd.CommandText = """
                                SELECT DISTINCT va_hex
                                FROM dump_methods
                                WHERE type_id = $tid
                                  AND va_hex IS NOT NULL
                                  AND (declaration LIKE $pat1 OR declaration LIKE $pat2)
                                """;
            vaCmd.Parameters.AddWithValue("$tid", typeId);
            vaCmd.Parameters.AddWithValue("$pat1", $"% {methodPart}(%");
            vaCmd.Parameters.AddWithValue("$pat2", $"% {methodPart}<%");
            using var vaReader = vaCmd.ExecuteReader();
            while (vaReader.Read())
                vaHexes.Add(vaReader.GetString(0));
        }

        foreach (var vaHex in vaHexes)
        {
            using var cmd = con.CreateCommand();
            cmd.CommandText = """
                              SELECT DISTINCT t.namespace, t.name, dm.declaration
                              FROM dump_methods dm
                              JOIN types t ON t.id = dm.type_id
                              WHERE dm.va_hex = $vaHex
                              """;
            cmd.Parameters.AddWithValue("$vaHex", vaHex);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var aliasNs = reader.GetString(0);
                var aliasType = reader.GetString(1);
                var decl = reader.GetString(2);
                var aliasMethod = ExtractMethodName(decl);
                if (aliasMethod is null) continue;

                if (aliasNs.StartsWith("System.", StringComparison.Ordinal) ||
                    aliasNs.StartsWith("Mono.", StringComparison.Ordinal))
                {
                    return true;
                }

                var fullAliasType = string.IsNullOrEmpty(aliasNs) ? aliasType : $"{aliasNs}.{aliasType}";
                var fullKey = $"{fullAliasType}.{aliasMethod}";
                var shortKey = $"{aliasType}.{aliasMethod}";
                if (referencedCallees.Contains(fullKey) ||
                    referencedCallees.Contains(shortKey) ||
                    inlinedCallees.Contains(fullKey) ||
                    inlinedCallees.Contains(shortKey))
                {
                    return true;
                }
            }
        }

        if (icfAliases is not null
            && icfAliases.TryGetValue($"{typePart}.{methodPart}", out var configuredAliases)
            && configuredAliases.Any(alias => referencedCallees.Contains(alias) || inlinedCallees.Contains(alias)))
        {
            return true;
        }

        return false;
    }

    private static List<long> ResolveCandidateCalledVas(
        SqliteConnection con,
        HashSet<(string FullType, string MethodName, int ParamCount)> calledMethods,
        HashSet<long> excludeAddresses)
    {
        var vas = new List<long>();
        var seen = new HashSet<long>(excludeAddresses);

        foreach (var (calledType, methodName, _) in calledMethods)
        {
            if (vas.Count >= MaxExtraFactAddresses)
                break;

            foreach (var (typeId, _) in ResolveTypeIds(con, calledType))
            {
                using var cmd = con.CreateCommand();
                if (methodName == ".ctor")
                {
                    var shortName = calledType.Contains('.') ? calledType[(calledType.LastIndexOf('.') + 1)..] : calledType;
                    cmd.CommandText = """
                                      SELECT DISTINCT va
                                      FROM dump_methods
                                      WHERE type_id = $tid AND va IS NOT NULL
                                        AND (declaration LIKE '% .ctor(%' OR declaration LIKE $pat)
                                      """;
                    cmd.Parameters.AddWithValue("$tid", typeId);
                    cmd.Parameters.AddWithValue("$pat", $"% {shortName}(%");
                }
                else
                {
                    cmd.CommandText = """
                                      SELECT DISTINCT va
                                      FROM dump_methods
                                      WHERE type_id = $tid AND va IS NOT NULL
                                        AND (declaration LIKE $pat1 OR declaration LIKE $pat2)
                                      """;
                    cmd.Parameters.AddWithValue("$tid", typeId);
                    cmd.Parameters.AddWithValue("$pat1", $"% {methodName}(%");
                    cmd.Parameters.AddWithValue("$pat2", $"% {methodName}<%");
                }

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var va = reader.GetInt64(0);
                    if (seen.Add(va))
                    {
                        vas.Add(va);
                        if (vas.Count >= MaxExtraFactAddresses)
                            return vas;
                    }
                }
            }
        }

        return vas;
    }

    private static string? ExtractMethodName(string decl)
    {
        var open = decl.IndexOf('(');
        if (open <= 0) return null;
        var prefix = decl[..open].Trim();
        var space = prefix.LastIndexOf(' ');
        var name = space >= 0 ? prefix[(space + 1)..] : prefix;
        var gen = name.IndexOf('<');
        if (gen > 0 && !name.StartsWith('<')) name = name[..gen];
        return name;
    }

    private static (string FullKey, string ShortKey, string TypePart, string MethodPart)?
        NormalizeNativeCallee(string raw)
    {
        if (raw.StartsWith('?')) return null;
        var sep = raw.IndexOf("$$", StringComparison.Ordinal);
        if (sep <= 0) return null;

        var typePart = raw[..sep];
        var methodPart = raw[(sep + 2)..];

        // Skip compiler-generated local functions, lambdas, closures, and iterator/async state machines
        // before StripGenerics truncates names starting with '<' to empty strings.
        if (methodPart.StartsWith('<') ||
            typePart.StartsWith('<') ||
            typePart.Contains(".<", StringComparison.Ordinal))
        {
            return null;
        }

        // Strip generic arguments and IDA collision suffixes (_6447405072)
        typePart = StripGenerics(typePart);
        methodPart = StripGenerics(methodPart);
        var underscoreAddr = methodPart.LastIndexOf('_');
        if (underscoreAddr > 0 && long.TryParse(methodPart[(underscoreAddr + 1)..], out _))
            methodPart = methodPart[..underscoreAddr];

        // Skip runtime/BCL/operator/compiler-folded internals that have no 1:1 C# call syntax
        if (string.IsNullOrEmpty(typePart) ||
            string.IsNullOrEmpty(methodPart) ||
            typePart.EndsWith('.') ||
            methodPart is ".ctor" or ".cctor" ||
            methodPart.StartsWith("op_", StringComparison.Ordinal) ||
            methodPart.StartsWith("Internal_", StringComparison.Ordinal) ||
            typePart.StartsWith("System.", StringComparison.Ordinal) ||
            typePart.StartsWith("Mono.", StringComparison.Ordinal) ||
            typePart.StartsWith("UnityEngine.Bindings.", StringComparison.Ordinal) ||
            typePart.StartsWith("UnityEngine.Scripting.", StringComparison.Ordinal) ||
            typePart.StartsWith("__", StringComparison.Ordinal))
        {
            return null;
        }

        // Skip UnityEngine property/transform getters and *_Injected icall wrappers
        if (typePart.StartsWith("UnityEngine.", StringComparison.Ordinal))
        {
            if (methodPart.EndsWith("_Injected", StringComparison.Ordinal))
                return null;
            if ((methodPart.StartsWith("get_", StringComparison.Ordinal) ||
                 methodPart.StartsWith("set_", StringComparison.Ordinal)) &&
                methodPart is "get_transform" or "get_gameObject" or "get_enabled" or "get_Instance")
            {
                return null;
            }
        }

        var shortType = typePart.Contains('.') ? typePart[(typePart.LastIndexOf('.') + 1)..] : typePart;
        return ($"{typePart}.{methodPart}", $"{shortType}.{methodPart}", typePart, methodPart);
    }

    private static string StripGenerics(string s)
    {
        var lt = s.IndexOf('<');
        return lt >= 0 ? s[..lt] : s;
    }
}
