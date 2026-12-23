using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services.Serialization;
using Sfm.Tools.Services.Polish;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Mods;

internal readonly record struct XmlDocHarvestStats(int PlanFiles, int TotalComments, int MatchedComments);

internal static class ModXmlDocHarvester
{
    private static readonly string[] ParameterModifierPrefixes = ["ref ", "out ", "in ", "params ",];

    public static (byte[]? XmlBytes, XmlDocHarvestStats Stats) HarvestFromPlans(
        string plansAssemblyDir,
        ModuleDefinition module,
        bool isIl2Cpp,
        SerializationService serialization,
        ILogger logger)
    {
        var planFiles = PolishBatchVerifier.EnumeratePlanFiles(plansAssemblyDir)
            .Where(p => p.RelativePath.EndsWith(".cs.json", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (planFiles.Count == 0)
            return (null, default);

        var typeIndex = new ModuleTypeIndex(module);
        var docMap = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var validPlanCount = 0;
        var totalComments = 0;
        var matchedComments = 0;

        foreach (var (relativePath, fullPath) in planFiles)
        {
            PolishPlan? plan;
            try
            {
                plan = serialization.DeserializeJson<PolishPlan?>(File.ReadAllText(fullPath));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Skipping malformed polish plan '{PlanPath}' while harvesting XML docs", fullPath);
                continue;
            }

            validPlanCount++;
            if (plan is null || plan.Comments.Count == 0)
                continue;

            var lastSlash = relativePath.LastIndexOf('/');
            var nsHint = lastSlash > 0 ? relativePath[..lastSlash].Replace('/', '.') : "";
            var reverseMemberRenames = BuildReverseMemberRenames(plan);

            foreach (var comment in plan.Comments)
            {
                if (string.IsNullOrWhiteSpace(comment.Summary))
                    continue;

                totalComments++;

                var kind = comment.Target.Trim().ToLowerInvariant();
                var requestedType = kind == "type"
                    ? (!string.IsNullOrWhiteSpace(comment.Name) ? comment.Name.Trim() : (comment.Type ?? "").Trim())
                    : (comment.Type ?? "").Trim();

                var typeDef = typeIndex.Resolve(requestedType, nsHint);
                if (typeDef is null)
                    continue;

                var docId = ResolveDocId(kind, comment, typeDef, reverseMemberRenames, isIl2Cpp);
                if (docId is null)
                    continue;

                if (docMap.TryAdd(docId, comment.Summary.Trim()))
                {
                    matchedComments++;
                }
                else
                {
                    logger.LogDebug("Duplicate XML doc ID '{DocId}' in '{PlanPath}'; keeping first summary", docId, relativePath);
                }
            }
        }

        if (docMap.Count == 0)
            return (null, new XmlDocHarvestStats(validPlanCount, totalComments, 0));

        var assemblyName = module.Assembly?.Name?.Value ?? Path.GetFileName(plansAssemblyDir);
        var xmlBytes = XmlDocIdFormatter.BuildXmlDocumentBytes(assemblyName, docMap);
        return (xmlBytes, new XmlDocHarvestStats(validPlanCount, totalComments, matchedComments));
    }

    private static Dictionary<(string Type, string NewName), string> BuildReverseMemberRenames(PolishPlan plan)
    {
        var reverseRenames = new Dictionary<(string Type, string NewName), string>();
        foreach (var r in plan.Renames)
        {
            if (string.IsNullOrWhiteSpace(r.Old) || string.IsNullOrWhiteSpace(r.New))
                continue;
            if (string.Equals(r.Kind, "local", StringComparison.OrdinalIgnoreCase)
                || string.Equals(r.Kind, "parameter", StringComparison.OrdinalIgnoreCase))
                continue;

            var normalizedType = NormalizeTypeKey(r.Type ?? "");
            reverseRenames[(normalizedType, r.New.Trim())] = r.Old.Trim();
        }

        return reverseRenames;
    }

    private static string? ResolveDocId(
        string kind,
        CommentEntry comment,
        TypeDefinition typeDef,
        Dictionary<(string Type, string NewName), string> reverseRenames,
        bool isIl2Cpp)
    {
        var typeDocName = XmlDocIdFormatter.FormatTypeDocName(typeDef);

        return kind switch
        {
            "type" => $"T:{typeDocName}",
            "field" => ResolveFieldDocId(comment, typeDef, typeDocName, reverseRenames, isIl2Cpp),
            "property" => ResolvePropertyDocId(comment, typeDef, typeDocName, reverseRenames),
            "method" => ResolveMethodDocId(comment, typeDef, typeDocName, reverseRenames),
            _ => null,
        };
    }

    private static string? ResolveFieldDocId(
        CommentEntry comment,
        TypeDefinition typeDef,
        string typeDocName,
        Dictionary<(string Type, string NewName), string> reverseRenames,
        bool isIl2Cpp)
    {
        var req = (comment.Name ?? "").Trim();
        var orig = Unrename(typeDef, typeDocName, req, reverseRenames);

        var field = typeDef.Fields.FirstOrDefault(f => f.Name?.Value == orig || f.Name?.Value == req);
        if (field?.Name is { } fieldName)
            return $"F:{typeDocName}.{fieldName.Value}";

        if (isIl2Cpp)
        {
            var prop = typeDef.Properties.FirstOrDefault(p => p.Name?.Value == orig || p.Name?.Value == req);
            if (prop?.Name is { } propName)
                return $"P:{typeDocName}.{propName.Value}";
        }

        return null;
    }

    private static string? ResolvePropertyDocId(
        CommentEntry comment,
        TypeDefinition typeDef,
        string typeDocName,
        Dictionary<(string Type, string NewName), string> reverseRenames)
    {
        var req = (comment.Name ?? "").Trim();
        var orig = Unrename(typeDef, typeDocName, req, reverseRenames);
        var prop = typeDef.Properties.FirstOrDefault(p => p.Name?.Value == orig || p.Name?.Value == req);
        return prop?.Name is { } propName ? $"P:{typeDocName}.{propName.Value}" : null;
    }

    private static string? ResolveMethodDocId(
        CommentEntry comment,
        TypeDefinition typeDef,
        string typeDocName,
        Dictionary<(string Type, string NewName), string> reverseRenames)
    {
        var reqRaw = (comment.Method ?? comment.Name ?? "").Trim();
        var reqOrig = Unrename(typeDef, typeDocName, reqRaw, reverseRenames);
        var leafTypeName = TypeNameHelper.StripGenericArity(typeDef.Name?.Value ?? "");
        var isCtor = reqRaw == ".ctor" || reqRaw == leafTypeName || reqOrig == ".ctor";

        var candidates = typeDef.Methods
            .Where(m =>
            {
                var mname = m.Name?.Value ?? "";
                var nameMatch = isCtor
                    ? mname == ".ctor"
                    : mname == reqOrig || mname == reqRaw;
                if (!nameMatch)
                    return false;

                return comment.ParameterTypes is null || m.Parameters.Count == comment.ParameterTypes.Count;
            })
            .ToList();

        if (candidates.Count == 0)
            return null;

        MethodDefinition? chosen;
        if (comment.ParameterTypes is null)
        {
            chosen = candidates[0];
        }
        else
        {
            var normalizedParams = comment.ParameterTypes.Select(NormalizePlanParamType).ToArray();
            chosen = candidates.FirstOrDefault(m => ParametersRoughlyMatch(m, normalizedParams));
            if (chosen is null)
                return null;
        }

        return XmlDocIdFormatter.FormatMethodDocId(typeDocName, chosen);
    }

    private static string Unrename(
        TypeDefinition typeDef,
        string typeDocName,
        string rawName,
        Dictionary<(string Type, string NewName), string> reverseRenames)
    {
        if (reverseRenames.Count == 0)
            return rawName;

        var fullKey = TypeNameHelper.StripGenericArity(typeDocName);
        if (reverseRenames.TryGetValue((fullKey, rawName), out var origFull))
            return origFull;

        var chainKey = TypeNameHelper.StripGenericArity(GetNestedChain(typeDef));
        if (reverseRenames.TryGetValue((chainKey, rawName), out var origChain))
            return origChain;

        var leafKey = TypeNameHelper.StripGenericArity(typeDef.Name?.Value ?? "");
        if (reverseRenames.TryGetValue((leafKey, rawName), out var origLeaf))
            return origLeaf;

        if (reverseRenames.TryGetValue(("", rawName), out var origAny))
            return origAny;

        return rawName;
    }

    private static bool ParametersRoughlyMatch(MethodDefinition method, string[] planSimpleNames)
    {
        for (var i = 0; i < planSimpleNames.Length; i++)
        {
            var actual = GetSimpleTypeName(method.Parameters[i].ParameterType);
            if (!string.Equals(actual, planSimpleNames[i], StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private static string NormalizePlanParamType(string raw)
    {
        var s = raw.Trim();
        foreach (var mod in ParameterModifierPrefixes)
        {
            if (s.StartsWith(mod, StringComparison.Ordinal))
                s = s[mod.Length..].Trim();
        }

        var arraySuffix = "";
        while (s.EndsWith(']'))
        {
            var open = s.LastIndexOf('[');
            if (open < 0)
                break;

            arraySuffix = s[open..] + arraySuffix;
            s = s[..open].Trim();
        }

        if (s.EndsWith('?'))
            s = s[..^1].Trim();

        s = TypeNameHelper.StripGenericArgs(s);
        var dot = s.LastIndexOf('.');
        if (dot >= 0)
            s = s[(dot + 1)..];

        s = s switch
        {
            "bool" => "Boolean",
            "byte" => "Byte",
            "sbyte" => "SByte",
            "short" => "Int16",
            "ushort" => "UInt16",
            "int" => "Int32",
            "uint" => "UInt32",
            "long" => "Int64",
            "ulong" => "UInt64",
            "float" => "Single",
            "double" => "Double",
            "decimal" => "Decimal",
            "char" => "Char",
            "string" => "String",
            "object" => "Object",
            "void" => "Void",
            _ => s,
        };

        return s + arraySuffix;
    }

    private static string GetSimpleTypeName(TypeSignature sig)
    {
        while (true)
        {
            switch (sig)
            {
                case GenericInstanceTypeSignature gi:
                {
                    var name = TypeNameHelper.StripGenericArity(gi.GenericType.Name?.Value ?? "");
                    if (name == "Nullable" && gi.TypeArguments.Count == 1)
                    {
                        sig = gi.TypeArguments[0];
                        continue;
                    }

                    return name;
                }
                case SzArrayTypeSignature szArr:
                    return GetSimpleTypeName(szArr.BaseType) + "[]";
                case ArrayTypeSignature arr:
                    return $"{GetSimpleTypeName(arr.BaseType)}[{new string(',', arr.Rank - 1)}]";
                case TypeSpecificationSignature spec:
                    sig = spec.BaseType;
                    continue;
                default:
                    return TypeNameHelper.StripGenericArity(sig.Name);
            }
        }
    }

    private static string NormalizeTypeKey(string raw) =>
        TypeNameHelper.StripGenericArity(TypeNameHelper.StripGenericArgs(raw.Trim().Replace('+', '.').Replace('/', '.')));

    private static string GetNestedChain(TypeDefinition type) =>
        type.DeclaringType is not null
            ? $"{GetNestedChain(type.DeclaringType)}.{type.Name?.Value}"
            : type.Name?.Value ?? "";

    private sealed class ModuleTypeIndex
    {
        private readonly Dictionary<string, TypeDefinition> _byFullExact = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<TypeDefinition>> _byFullNoArity = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<TypeDefinition>> _byShortNoArity = new(StringComparer.Ordinal);

        public ModuleTypeIndex(ModuleDefinition module)
        {
            foreach (var type in module.GetAllTypes())
            {
                if (type.IsModuleType)
                    continue;

                var full = XmlDocIdFormatter.FormatTypeDocName(type);
                _byFullExact.TryAdd(full, type);

                AddToMultiMap(_byFullNoArity, TypeNameHelper.StripGenericArity(full), type);

                var chain = TypeNameHelper.StripGenericArity(GetNestedChain(type));
                AddToMultiMap(_byShortNoArity, chain, type);

                var leaf = TypeNameHelper.StripGenericArity(type.Name?.Value ?? "");
                if (leaf != chain)
                    AddToMultiMap(_byShortNoArity, leaf, type);
            }
        }

        public TypeDefinition? Resolve(string requested, string nsHint)
        {
            if (string.IsNullOrWhiteSpace(requested))
                return null;

            var normalized = requested.Replace('+', '.').Replace('/', '.');
            var noAngles = TypeNameHelper.StripGenericArgs(normalized);

            if (_byFullExact.TryGetValue(normalized, out var exact))
                return exact;

            if (!string.IsNullOrEmpty(nsHint))
            {
                var withNs = $"{nsHint}.{normalized}";
                if (_byFullExact.TryGetValue(withNs, out var exactNs))
                    return exactNs;

                var withNsNoArity = TypeNameHelper.StripGenericArity($"{nsHint}.{noAngles}");
                if (_byFullNoArity.TryGetValue(withNsNoArity, out var nsMatches) && nsMatches.Count == 1)
                    return nsMatches[0];
            }

            var noArity = TypeNameHelper.StripGenericArity(noAngles);
            if (_byFullNoArity.TryGetValue(noArity, out var fullMatches) && fullMatches.Count == 1)
                return fullMatches[0];

            if (_byShortNoArity.TryGetValue(noArity, out var shortMatches))
            {
                if (shortMatches.Count == 1)
                    return shortMatches[0];

                if (!string.IsNullOrEmpty(nsHint))
                {
                    var best = shortMatches.FirstOrDefault(t =>
                        string.Equals(t.Namespace?.Value ?? "", nsHint, StringComparison.Ordinal));
                    if (best is not null)
                        return best;
                }
            }

            return null;
        }

        private static void AddToMultiMap(Dictionary<string, List<TypeDefinition>> map, string key, TypeDefinition value)
        {
            if (!map.TryGetValue(key, out var list))
            {
                list = [];
                map[key] = list;
            }

            list.Add(value);
        }
    }
}
