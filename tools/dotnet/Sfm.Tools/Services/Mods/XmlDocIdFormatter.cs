using System.Xml.Linq;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Mods;

internal static class XmlDocIdFormatter
{
    public static string FormatTypeDocName(ITypeDefOrRef type)
    {
        if (type.DeclaringType is not null)
            return $"{FormatTypeDocName(type.DeclaringType)}.{type.Name?.Value}";

        var ns = type.Namespace?.Value ?? "";
        return string.IsNullOrEmpty(ns) ? type.Name?.Value ?? "" : $"{ns}.{type.Name?.Value}";
    }

    public static string FormatMethodDocId(string typeDocName, MethodDefinition method)
    {
        var rawName = method.Name?.Value ?? "";
        var docMethodName = rawName.Replace('.', '#');
        var aritySuffix = method.GenericParameters.Count > 0 ? $"``{method.GenericParameters.Count}" : "";

        if (method.Parameters.Count == 0)
            return $"M:{typeDocName}.{docMethodName}{aritySuffix}";

        var paramList = string.Join(',', method.Parameters.Select(p => FormatTypeSignature(p.ParameterType)));
        return $"M:{typeDocName}.{docMethodName}{aritySuffix}({paramList})";
    }

    public static byte[] BuildXmlDocumentBytes(string assemblyName, SortedDictionary<string, string> summaries)
    {
        var memberElements = summaries.Select(kvp =>
            new XElement("member",
                new XAttribute("name", kvp.Key),
                new XElement("summary", kvp.Value)));

        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement("doc",
                new XElement("assembly", new XElement("name", assemblyName)),
                new XElement("members", memberElements)));

        return ModRefsNupkgBuilder.SerializeXmlBytes(doc, omitDeclaration: false);
    }

    private static string FormatTypeSignature(TypeSignature sig)
    {
        switch (sig)
        {
            case ByReferenceTypeSignature byRef:
                return FormatTypeSignature(byRef.BaseType) + "@";
            case PointerTypeSignature ptr:
                return FormatTypeSignature(ptr.BaseType) + "*";
            case SzArrayTypeSignature szArr:
                return FormatTypeSignature(szArr.BaseType) + "[]";
            case ArrayTypeSignature arr:
            {
                var dims = string.Join(',', Enumerable.Repeat("0:", arr.Rank));
                return $"{FormatTypeSignature(arr.BaseType)}[{dims}]";
            }
            case GenericParameterSignature gp:
                return gp.ParameterType == GenericParameterType.Type ? $"`{gp.Index}" : $"``{gp.Index}";
            case GenericInstanceTypeSignature gi:
            {
                var baseName = TypeNameHelper.StripGenericArity(FormatTypeDocName(gi.GenericType));
                var args = string.Join(',', gi.TypeArguments.Select(FormatTypeSignature));
                return $"{baseName}{{{args}}}";
            }
            case CustomModifierTypeSignature mod:
                return FormatTypeSignature(mod.BaseType);
            case TypeDefOrRefSignature tdor:
                return FormatTypeDocName(tdor.Type);
            default:
                return sig.FullName.Replace('/', '.');
        }
    }
}
