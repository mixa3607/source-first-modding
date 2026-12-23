#nullable enable

using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;

namespace PackRefsPoc;

internal readonly record struct XmlDocStats(int PlanFiles, int ExtractedComments, int MatchedMembers, int UnmatchedMembers);

internal static class XmlDocHarvester
{
    private sealed class PolishPlanDto
    {
        [JsonPropertyName("renames")]
        public List<RenameDto>? Renames { get; set; }

        [JsonPropertyName("comments")]
        public List<CommentDto>? Comments { get; set; }
    }

    private sealed class RenameDto
    {
        [JsonPropertyName("type")]
        public string? Type { get; set; }

        [JsonPropertyName("kind")]
        public string? Kind { get; set; }

        [JsonPropertyName("old")]
        public string? Old { get; set; }

        [JsonPropertyName("new")]
        public string? New { get; set; }
    }

    private sealed class CommentDto
    {
        [JsonPropertyName("target")]
        public string? Target { get; set; }

        [JsonPropertyName("type")]
        public string? Type { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("method")]
        public string? Method { get; set; }

        [JsonPropertyName("parameterTypes")]
        public List<string>? ParameterTypes { get; set; }

        [JsonPropertyName("summary")]
        public string? Summary { get; set; }
    }

    public static (string? XmlContent, XmlDocStats Stats) HarvestFromPlans(
        string plansAssemblyDir,
        ModuleDefinition module,
        bool isIl2Cpp)
    {
        if (!Directory.Exists(plansAssemblyDir))
            return (null, default);

        string[] planFiles = Directory.GetFiles(plansAssemblyDir, "*.json", SearchOption.AllDirectories);
        if (planFiles.Length == 0)
            return (null, default);

        // Index all types in the module by full doc name, stripped full name, and short/nested names
        var allTypes = module.GetAllTypes().Where(t => !t.IsModuleType).ToList();
        var byFullExact = new Dictionary<string, TypeDefinition>(StringComparer.Ordinal);
        var byFullNoArity = new Dictionary<string, List<TypeDefinition>>(StringComparer.Ordinal);
        var byShortNoArity = new Dictionary<string, List<TypeDefinition>>(StringComparer.Ordinal);

        foreach (TypeDefinition type in allTypes)
        {
            string full = GetTypeDocName(type);
            byFullExact.TryAdd(full, type);

            string fullNoArity = StripAllArity(full);
            AddToMultiMap(byFullNoArity, fullNoArity, type);

            // Also index by un-namespaced chain (e.g. "Outer.Inner" and "Inner")
            string chain = StripAllArity(GetNestedChain(type));
            AddToMultiMap(byShortNoArity, chain, type);
            string leaf = StripArity(type.Name?.Value ?? "");
            if (leaf != chain)
                AddToMultiMap(byShortNoArity, leaf, type);
        }

        var docMap = new SortedDictionary<string, string>(StringComparer.Ordinal);
        int extracted = 0;
        int matched = 0;
        int unmatched = 0;

        foreach (string planFile in planFiles.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            PolishPlanDto? plan;
            try
            {
                plan = JsonSerializer.Deserialize<PolishPlanDto>(File.ReadAllText(planFile));
            }
            catch
            {
                continue;
            }

            if (plan?.Comments is null || plan.Comments.Count == 0)
                continue;

            // Relative directory hint for namespace disambiguation (e.g. ArcCreate/Compose/Timeline)
            string relPath = Path.GetRelativePath(plansAssemblyDir, planFile).Replace('\\', '/');
            string? relDir = Path.GetDirectoryName(relPath)?.Replace('\\', '/');
            string nsHint = string.IsNullOrEmpty(relDir) ? "" : relDir.Replace('/', '.');

            // Reverse map for member renames (newName -> oldName) so comments targeting renamed members
            // still resolve against original names in the binary DLL.
            var reverseMemberRenames = new Dictionary<(string Type, string NewName), string>();
            if (plan.Renames is not null)
            {
                foreach (RenameDto r in plan.Renames)
                {
                    if (string.IsNullOrWhiteSpace(r.Old) || string.IsNullOrWhiteSpace(r.New))
                        continue;
                    if (string.Equals(r.Kind, "local", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(r.Kind, "parameter", StringComparison.OrdinalIgnoreCase))
                        continue;
                    reverseMemberRenames[(StripAllArity((r.Type ?? "").Trim()), r.New.Trim())] = r.Old.Trim();
                }
            }

            foreach (CommentDto comment in plan.Comments)
            {
                if (string.IsNullOrWhiteSpace(comment.Summary))
                    continue;
                extracted++;

                string kind = (comment.Target ?? "").Trim().ToLowerInvariant();
                string requestedType = kind == "type"
                    ? (!string.IsNullOrWhiteSpace(comment.Name) ? comment.Name!.Trim() : (comment.Type ?? "").Trim())
                    : (comment.Type ?? "").Trim();

                TypeDefinition? typeDef = ResolveType(requestedType, nsHint, byFullExact, byFullNoArity, byShortNoArity);
                if (typeDef is null)
                {
                    unmatched++;
                    continue;
                }

                string? docId = ResolveDocId(kind, comment, typeDef, reverseMemberRenames, isIl2Cpp);
                if (docId is null)
                {
                    unmatched++;
                    continue;
                }

                string formattedSummary = FormatSummaryXml(comment.Summary);
                if (docMap.TryAdd(docId, formattedSummary))
                    matched++;
            }
        }

        if (docMap.Count == 0)
            return (null, new XmlDocStats(planFiles.Length, extracted, 0, unmatched));

        string assemblyName = module.Assembly?.Name?.Value ?? Path.GetFileName(plansAssemblyDir);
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

        return (sb.ToString(), new XmlDocStats(planFiles.Length, extracted, matched, unmatched));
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

        string normalized = requested.Replace('+', '.').Replace('/', '.');
        // Strip generic angle brackets like Foo<T> -> Foo
        string noAngles = StripGenericAngleBrackets(normalized);

        if (byFullExact.TryGetValue(normalized, out TypeDefinition? exact))
            return exact;

        if (!string.IsNullOrEmpty(nsHint))
        {
            string withNs = $"{nsHint}.{normalized}";
            if (byFullExact.TryGetValue(withNs, out TypeDefinition? exactNs))
                return exactNs;
            string withNsNoArity = StripAllArity($"{nsHint}.{noAngles}");
            if (byFullNoArity.TryGetValue(withNsNoArity, out List<TypeDefinition>? nsMatches) && nsMatches.Count == 1)
                return nsMatches[0];
        }

        string noArity = StripAllArity(noAngles);
        if (byFullNoArity.TryGetValue(noArity, out List<TypeDefinition>? fullMatches) && fullMatches.Count == 1)
            return fullMatches[0];

        if (byShortNoArity.TryGetValue(noArity, out List<TypeDefinition>? shortMatches))
        {
            if (shortMatches.Count == 1)
                return shortMatches[0];
            if (!string.IsNullOrEmpty(nsHint))
            {
                // Prefer the one whose namespace matches or ends with a suffix of nsHint
                TypeDefinition? best = shortMatches.FirstOrDefault(t =>
                    string.Equals(t.Namespace?.Value ?? "", nsHint, StringComparison.Ordinal));
                if (best is not null)
                    return best;
            }
        }

        return null;
    }

    private static string? ResolveDocId(
        string kind,
        CommentDto comment,
        TypeDefinition typeDef,
        Dictionary<(string Type, string NewName), string> reverseRenames,
        bool isIl2Cpp)
    {
        string typeDocName = GetTypeDocName(typeDef);
        string typeShort = StripAllArity(GetNestedChain(typeDef));

        string Unrename(string rawName)
        {
            if (reverseRenames.TryGetValue((typeShort, rawName), out string? orig))
                return orig;
            string leaf = StripArity(typeDef.Name?.Value ?? "");
            if (reverseRenames.TryGetValue((leaf, rawName), out string? origLeaf))
                return origLeaf;
            if (reverseRenames.TryGetValue(("", rawName), out string? origAny))
                return origAny;
            return rawName;
        }

        switch (kind)
        {
            case "type":
                return $"T:{typeDocName}";

            case "field":
            {
                string req = (comment.Name ?? "").Trim();
                string orig = Unrename(req);
                if (typeDef.Fields.Any(f => f.Name?.Value == orig || f.Name?.Value == req))
                {
                    string matchedName = typeDef.Fields.First(f => f.Name?.Value == orig || f.Name?.Value == req).Name!.Value;
                    return $"F:{typeDocName}.{matchedName}";
                }
                if (isIl2Cpp && typeDef.Properties.Any(p => p.Name?.Value == orig || p.Name?.Value == req))
                {
                    string matchedName = typeDef.Properties.First(p => p.Name?.Value == orig || p.Name?.Value == req).Name!.Value;
                    return $"P:{typeDocName}.{matchedName}";
                }
                return null;
            }

            case "property":
            {
                string req = (comment.Name ?? "").Trim();
                string orig = Unrename(req);
                PropertyDefinition? prop = typeDef.Properties.FirstOrDefault(p => p.Name?.Value == orig || p.Name?.Value == req);
                return prop is not null ? $"P:{typeDocName}.{prop.Name!.Value}" : null;
            }

            case "event":
            {
                string req = (comment.Name ?? "").Trim();
                string orig = Unrename(req);
                EventDefinition? ev = typeDef.Events.FirstOrDefault(e => e.Name?.Value == orig || e.Name?.Value == req);
                if (ev is not null)
                    return $"E:{typeDocName}.{ev.Name!.Value}";
                if (isIl2Cpp)
                {
                    PropertyDefinition? prop = typeDef.Properties.FirstOrDefault(p => p.Name?.Value == orig || p.Name?.Value == req);
                    if (prop is not null)
                        return $"P:{typeDocName}.{prop.Name!.Value}";
                }
                return null;
            }

            case "method":
            {
                string reqRaw = (comment.Method ?? comment.Name ?? "").Trim();
                string reqOrig = Unrename(reqRaw);
                string leafTypeName = StripArity(typeDef.Name?.Value ?? "");
                bool isCtor = reqRaw == ".ctor" || reqRaw == leafTypeName || reqOrig == ".ctor";

                var candidates = typeDef.Methods
                    .Where(m =>
                    {
                        string mname = m.Name?.Value ?? "";
                        bool nameMatch = isCtor
                            ? mname == ".ctor"
                            : (mname == reqOrig || mname == reqRaw);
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
                    string[] normalizedParams = comment.ParameterTypes.Select(NormalizePlanParamType).ToArray();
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
        string trimmed = summary.Trim();
        // If already wrapped in <summary>...</summary> and valid XML, preserve it
        if (trimmed.StartsWith("<summary", StringComparison.Ordinal))
        {
            try
            {
                XElement parsed = XElement.Parse($"<member>{trimmed}</member>");
                return string.Concat(parsed.Nodes().Select(n => n.ToString(SaveOptions.DisableFormatting)));
            }
            catch
            {
                // Fall through to safe escaping
            }
        }
        return new XElement("summary", trimmed).ToString(SaveOptions.DisableFormatting);
    }

    private static bool ParametersRoughlyMatch(MethodDefinition method, string[] planSimpleNames)
    {
        for (int i = 0; i < planSimpleNames.Length; i++)
        {
            string actual = GetSimpleTypeName(method.Parameters[i].ParameterType);
            if (!string.Equals(actual, planSimpleNames[i], StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private static string NormalizePlanParamType(string raw)
    {
        string s = raw.Trim();
        foreach (string mod in new[] { "ref ", "out ", "in ", "params " })
        {
            if (s.StartsWith(mod, StringComparison.Ordinal))
                s = s[mod.Length..].Trim();
        }
        bool isArray = s.EndsWith("[]", StringComparison.Ordinal);
        if (isArray)
            s = s[..^2].Trim();
        if (s.EndsWith('?'))
            s = s[..^1].Trim();
        s = StripGenericAngleBrackets(s);
        int dot = s.LastIndexOf('.');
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
        return StripArity(sig.Name ?? "");
    }

    private static string StripGenericAngleBrackets(string s)
    {
        int lt = s.IndexOf('<');
        return lt >= 0 ? s[..lt] : s;
    }

    private static string StripArity(string name)
    {
        int tick = name.IndexOf('`');
        return tick >= 0 ? name[..tick] : name;
    }

    private static string StripAllArity(string dotted) =>
        string.Join('.', dotted.Split('.').Select(StripArity));

    private static string GetNestedChain(TypeDefinition type) =>
        type.DeclaringType is not null
            ? $"{GetNestedChain(type.DeclaringType)}.{type.Name?.Value}"
            : (type.Name?.Value ?? "");

    private static string GetTypeDocName(TypeDefinition type)
    {
        if (type.DeclaringType is not null)
            return $"{GetTypeDocName(type.DeclaringType)}.{type.Name?.Value}";
        string ns = type.Namespace?.Value ?? "";
        return string.IsNullOrEmpty(ns) ? (type.Name?.Value ?? "") : $"{ns}.{type.Name?.Value}";
    }

    private static void AddToMultiMap(Dictionary<string, List<TypeDefinition>> map, string key, TypeDefinition value)
    {
        if (!map.TryGetValue(key, out List<TypeDefinition>? list))
        {
            list = [];
            map[key] = list;
        }
        list.Add(value);
    }

    private static string FormatMethodDocId(string typeDocName, MethodDefinition method)
    {
        string rawName = method.Name?.Value ?? "";
        string docMethodName = rawName.Replace('.', '#');
        string aritySuffix = method.GenericParameters.Count > 0 ? $"``{method.GenericParameters.Count}" : "";

        if (method.Parameters.Count == 0)
            return $"M:{typeDocName}.{docMethodName}{aritySuffix}";

        string paramList = string.Join(',', method.Parameters.Select(p => FormatTypeSigForDocId(p.ParameterType)));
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
                string dims = string.Join(',', Enumerable.Repeat("0:", arr.Rank));
                return $"{FormatTypeSigForDocId(arr.BaseType)}[{dims}]";
            }
            case GenericParameterSignature gp:
                return gp.ParameterType == GenericParameterType.Type ? $"`{gp.Index}" : $"``{gp.Index}";
            case GenericInstanceTypeSignature gi:
            {
                string baseName = StripArity(FormatTypeDefOrRefForDocId(gi.GenericType));
                string args = string.Join(',', gi.TypeArguments.Select(FormatTypeSigForDocId));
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
        string ns = type.Namespace?.Value ?? "";
        return string.IsNullOrEmpty(ns) ? (type.Name?.Value ?? "") : $"{ns}.{type.Name?.Value}";
    }
}
