using System.Security;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using Sfm.Tools.Services.Polish;

namespace Sfm.Tools.Services.Mods;

internal readonly record struct XmlDocHarvestStats(int PlanFiles, int TotalComments, int MatchedComments);

internal static class ModXmlDocHarvester
{
    public static (string? XmlContent, XmlDocHarvestStats Stats) HarvestFromPlans(
        string plansAssemblyDir,
        ModuleDefinition module,
        bool isIl2Cpp)
    {
        if (!Directory.Exists(plansAssemblyDir))
            return (null, default);

        var planFiles = Directory.GetFiles(plansAssemblyDir, "*.json", SearchOption.AllDirectories);
        if (planFiles.Length == 0)
            return (null, default);

        var allTypes = module.GetAllTypes().Where(t => !t.IsModuleType).ToList();
        var byFullExact = new Dictionary<string, TypeDefinition>(StringComparer.Ordinal);
        var byFullNoArity = new Dictionary<string, List<TypeDefinition>>(StringComparer.Ordinal);
        var byShortNoArity = new Dictionary<string, List<TypeDefinition>>(StringComparer.Ordinal);

        foreach (var type in allTypes)
        {
            var full = GetTypeDocName(type);
            byFullExact.TryAdd(full, type);

            var fullNoArity = StripAllArity(full);
            AddToMultiMap(byFullNoArity, fullNoArity, type);

            var chain = StripAllArity(GetNestedChain(type));
            AddToMultiMap(byShortNoArity, chain, type);

            var leaf = StripArity(type.Name?.Value ?? "");
            if (leaf != chain)
                AddToMultiMap(byShortNoArity, leaf, type);
        }

        var docMap = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var totalComments = 0;
        var matchedComments = 0;

        foreach (var planFile in planFiles.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            PolishPlan? plan;
            try
            {
                plan = JsonSerializer.Deserialize<PolishPlan>(File.ReadAllText(planFile));
            }
            catch (JsonException)
            {
                continue;
            }

            if (plan is null || plan.Comments.Count == 0)
                continue;

            var relPath = Path.GetRelativePath(plansAssemblyDir, planFile).Replace('\\', '/');
            var relDir = Path.GetDirectoryName(relPath)?.Replace('\\', '/');
            var nsHint = string.IsNullOrEmpty(relDir) ? "" : relDir.Replace('/', '.');

            // Reverse map for member renames (newName -> oldName) so comments targeting renamed members
            // still resolve against original binary names in the assembly.
            var reverseMemberRenames = new Dictionary<(string Type, string NewName), string>();
            foreach (var r in plan.Renames)
            {
                if (string.IsNullOrWhiteSpace(r.Old) || string.IsNullOrWhiteSpace(r.New))
                    continue;
                if (string.Equals(r.Kind, "local", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(r.Kind, "parameter", StringComparison.OrdinalIgnoreCase))
                    continue;

                reverseMemberRenames[(StripAllArity((r.Type ?? "").Trim()), r.New.Trim())] = r.Old.Trim();
            }

            foreach (var comment in plan.Comments)
            {
                if (string.IsNullOrWhiteSpace(comment.Summary))
                    continue;

                totalComments++;

                var kind = comment.Target.Trim().ToLowerInvariant();
                var requestedType = kind == "type"
                    ? (!string.IsNullOrWhiteSpace(comment.Name) ? comment.Name.Trim() : (comment.Type ?? "").Trim())
                    : (comment.Type ?? "").Trim();

                var typeDef = ResolveType(requestedType, nsHint, byFullExact, byFullNoArity, byShortNoArity);
                if (typeDef is null)
                    continue;

                var docId = ResolveDocId(kind, comment, typeDef, reverseMemberRenames, isIl2Cpp);
                if (docId is null)
                    continue;

                var formattedSummary = FormatSummaryXml(comment.Summary);
                if (docMap.TryAdd(docId, formattedSummary))
                    matchedComments++;
            }
        }

        if (docMap.Count == 0)
            return (null, new XmlDocHarvestStats(planFiles.Length, totalComments, 0));

        var assemblyName = module.Assembly?.Name?.Value ?? Path.GetFileName(plansAssemblyDir);
        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        sb.AppendLine("<doc>");
        sb.AppendLine("  <assembly>");
        sb.Append("    <name>").Append(SecurityElement.Escape(assemblyName)).AppendLine("</name>");
        sb.AppendLine("  </assembly>");
        sb.AppendLine("  <members>");
        foreach (var (id, innerXml) in docMap)
        {
            sb.Append("    <member name=\"").Append(SecurityElement.Escape(id)).AppendLine("\">");
            sb.Append("      ").AppendLine(innerXml);
            sb.AppendLine("    </member>");
        }

        sb.AppendLine("  </members>");
        sb.AppendLine("</doc>");

        return (sb.ToString(), new XmlDocHarvestStats(planFiles.Length, totalComments, matchedComments));
    }

    private static TypeDefinition? ResolveType(
        string requested,
        string nsHint,
        Dictionary<string, TypeDefinition> byFullExact,
        Dictionary<string, List<TypeDefinition>> byFullNoArity,
        Dictionary<string, List<TypeDefinition>> byShortNoArity)
    {
        if (string.IsNullOrWhiteSpace(requested))
            return null;

        var normalized = requested.Replace('+', '.').Replace('/', '.');
        var noAngles = StripGenericAngleBrackets(normalized);

        if (byFullExact.TryGetValue(normalized, out var exact))
            return exact;

        if (!string.IsNullOrEmpty(nsHint))
        {
            var withNs = $"{nsHint}.{normalized}";
            if (byFullExact.TryGetValue(withNs, out var exactNs))
                return exactNs;

            var withNsNoArity = StripAllArity($"{nsHint}.{noAngles}");
            if (byFullNoArity.TryGetValue(withNsNoArity, out var nsMatches) && nsMatches.Count == 1)
                return nsMatches[0];
        }

        var noArity = StripAllArity(noAngles);
        if (byFullNoArity.TryGetValue(noArity, out var fullMatches) && fullMatches.Count == 1)
            return fullMatches[0];

        if (byShortNoArity.TryGetValue(noArity, out var shortMatches))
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

    private static string? ResolveDocId(
        string kind,
        CommentEntry comment,
        TypeDefinition typeDef,
        Dictionary<(string Type, string NewName), string> reverseRenames,
        bool isIl2Cpp)
    {
        var typeDocName = GetTypeDocName(typeDef);
        var typeShort = StripAllArity(GetNestedChain(typeDef));

        string Unrename(string rawName)
        {
            if (reverseRenames.TryGetValue((typeShort, rawName), out var orig))
                return orig;
            var leaf = StripArity(typeDef.Name?.Value ?? "");
            if (reverseRenames.TryGetValue((leaf, rawName), out var origLeaf))
                return origLeaf;
            if (reverseRenames.TryGetValue(("", rawName), out var origAny))
                return origAny;
            return rawName;
        }

        switch (kind)
        {
            case "type":
                return $"T:{typeDocName}";

            case "field":
            {
                var req = (comment.Name ?? "").Trim();
                var orig = Unrename(req);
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

            case "property":
            {
                var req = (comment.Name ?? "").Trim();
                var orig = Unrename(req);
                var prop = typeDef.Properties.FirstOrDefault(p => p.Name?.Value == orig || p.Name?.Value == req);
                return prop?.Name is { } propName ? $"P:{typeDocName}.{propName.Value}" : null;
            }

            case "event":
            {
                var req = (comment.Name ?? "").Trim();
                var orig = Unrename(req);
                var ev = typeDef.Events.FirstOrDefault(e => e.Name?.Value == orig || e.Name?.Value == req);
                if (ev?.Name is { } evName)
                    return $"E:{typeDocName}.{evName.Value}";

                if (isIl2Cpp)
                {
                    var prop = typeDef.Properties.FirstOrDefault(p => p.Name?.Value == orig || p.Name?.Value == req);
                    if (prop?.Name is { } propName)
                        return $"P:{typeDocName}.{propName.Value}";
                }

                return null;
            }

            case "method":
            {
                var reqRaw = (comment.Method ?? comment.Name ?? "").Trim();
                var reqOrig = Unrename(reqRaw);
                var leafTypeName = StripArity(typeDef.Name?.Value ?? "");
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

                MethodDefinition chosen;
                if (candidates.Count == 1 || comment.ParameterTypes is null)
                {
                    chosen = candidates[0];
                }
                else
                {
                    var normalizedParams = comment.ParameterTypes.Select(NormalizePlanParamType).ToArray();
                    chosen = candidates.FirstOrDefault(m => ParametersRoughlyMatch(m, normalizedParams)) ?? candidates[0];
                }

                return FormatMethodDocId(typeDocName, chosen);
            }

            default:
                return null;
        }
    }

    private static string FormatSummaryXml(string summary)
    {
        var trimmed = summary.Trim();
        if (trimmed.StartsWith("<summary", StringComparison.Ordinal))
        {
            try
            {
                var parsed = XElement.Parse($"<member>{trimmed}</member>");
                return string.Concat(parsed.Nodes().Select(n => n.ToString(SaveOptions.DisableFormatting)));
            }
            catch (System.Xml.XmlException)
            {
                // Fall through to plain escaped <summary> wrapper.
            }
        }

        return new XElement("summary", trimmed).ToString(SaveOptions.DisableFormatting);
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
        foreach (var mod in new[] { "ref ", "out ", "in ", "params ", })
        {
            if (s.StartsWith(mod, StringComparison.Ordinal))
                s = s[mod.Length..].Trim();
        }

        var isArray = s.EndsWith("[]", StringComparison.Ordinal);
        if (isArray)
            s = s[..^2].Trim();
        if (s.EndsWith('?'))
            s = s[..^1].Trim();

        s = StripGenericAngleBrackets(s);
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

        return isArray ? s + "[]" : s;
    }

    private static string GetSimpleTypeName(TypeSignature sig)
    {
        if (sig is GenericInstanceTypeSignature gi)
            return StripArity(gi.GenericType.Name?.Value ?? "");

        while (sig is TypeSpecificationSignature spec)
        {
            if (spec is SzArrayTypeSignature or ArrayTypeSignature)
                return GetSimpleTypeName(spec.BaseType) + "[]";
            sig = spec.BaseType;
            if (sig is GenericInstanceTypeSignature giInner)
                return StripArity(giInner.GenericType.Name?.Value ?? "");
        }

        return StripArity(sig.Name);
    }

    private static string StripGenericAngleBrackets(string s)
    {
        var lt = s.IndexOf('<');
        return lt >= 0 ? s[..lt] : s;
    }

    private static string StripArity(string name)
    {
        var tick = name.IndexOf('`');
        return tick >= 0 ? name[..tick] : name;
    }

    private static string StripAllArity(string dotted) =>
        string.Join('.', dotted.Split('.').Select(StripArity));

    private static string GetNestedChain(TypeDefinition type) =>
        type.DeclaringType is not null
            ? $"{GetNestedChain(type.DeclaringType)}.{type.Name?.Value}"
            : type.Name?.Value ?? "";

    private static string GetTypeDocName(TypeDefinition type)
    {
        if (type.DeclaringType is not null)
            return $"{GetTypeDocName(type.DeclaringType)}.{type.Name?.Value}";
        var ns = type.Namespace?.Value ?? "";
        return string.IsNullOrEmpty(ns) ? type.Name?.Value ?? "" : $"{ns}.{type.Name?.Value}";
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

    private static string FormatMethodDocId(string typeDocName, MethodDefinition method)
    {
        var rawName = method.Name?.Value ?? "";
        var docMethodName = rawName.Replace('.', '#');
        var aritySuffix = method.GenericParameters.Count > 0 ? $"``{method.GenericParameters.Count}" : "";

        if (method.Parameters.Count == 0)
            return $"M:{typeDocName}.{docMethodName}{aritySuffix}";

        var paramList = string.Join(',', method.Parameters.Select(p => FormatTypeSigForDocId(p.ParameterType)));
        return $"M:{typeDocName}.{docMethodName}{aritySuffix}({paramList})";
    }

    private static string FormatTypeSigForDocId(TypeSignature sig)
    {
        switch (sig)
        {
            case ByReferenceTypeSignature byRef:
                return FormatTypeSigForDocId(byRef.BaseType) + "@";
            case PointerTypeSignature ptr:
                return FormatTypeSigForDocId(ptr.BaseType) + "*";
            case SzArrayTypeSignature szArr:
                return FormatTypeSigForDocId(szArr.BaseType) + "[]";
            case ArrayTypeSignature arr:
            {
                var dims = string.Join(',', Enumerable.Repeat("0:", arr.Rank));
                return $"{FormatTypeSigForDocId(arr.BaseType)}[{dims}]";
            }
            case GenericParameterSignature gp:
                return gp.ParameterType == GenericParameterType.Type ? $"`{gp.Index}" : $"``{gp.Index}";
            case GenericInstanceTypeSignature gi:
            {
                var baseName = StripArity(FormatTypeDefOrRefForDocId(gi.GenericType));
                var args = string.Join(',', gi.TypeArguments.Select(FormatTypeSigForDocId));
                return $"{baseName}{{{args}}}";
            }
            case CustomModifierTypeSignature mod:
                return FormatTypeSigForDocId(mod.BaseType);
            case TypeDefOrRefSignature tdor:
                return FormatTypeDefOrRefForDocId(tdor.Type);
            default:
                return sig.FullName.Replace('/', '.');
        }
    }

    private static string FormatTypeDefOrRefForDocId(ITypeDefOrRef type)
    {
        if (type.DeclaringType is not null)
            return $"{FormatTypeDefOrRefForDocId(type.DeclaringType)}.{type.Name?.Value}";
        var ns = type.Namespace?.Value ?? "";
        return string.IsNullOrEmpty(ns) ? type.Name?.Value ?? "" : $"{ns}.{type.Name?.Value}";
    }
}
