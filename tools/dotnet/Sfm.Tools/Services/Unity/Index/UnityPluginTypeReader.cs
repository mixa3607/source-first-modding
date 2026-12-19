using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Data.Sqlite;
using Sfm.Tools.Services.Roslyn;
using Sfm.Tools.Services.Unity.Project;

namespace Sfm.Tools.Services.Unity.Index;

internal readonly record struct UnityScriptRow(
    string Guid,
    long FileId,
    string Assembly,
    string Namespace,
    string ClassName,
    string FullName,
    string ScriptPath);

internal static class UnityPluginTypeReader
{
    public static (List<UnityScriptRow> Rows, Dictionary<(string Guid, long FileId), string> Lookup) CollectScripts(
        string exportedProjectRoot,
        IReadOnlyDictionary<string, string> metaGuids,
        string? il2CppDbPath)
    {
        var rows = new List<UnityScriptRow>();
        var lookup = new Dictionary<(string Guid, long FileId), string>();

        var scriptsDir = Path.Combine(exportedProjectRoot, "Assets", "Scripts");
        if (Directory.Exists(scriptsDir))
        {
            var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview);
            var seenCsGuids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var cs in Directory.EnumerateFiles(scriptsDir, "*.cs", SearchOption.AllDirectories)
                         .OrderBy(p => p, StringComparer.Ordinal))
            {
                var rel = Path.GetRelativePath(exportedProjectRoot, cs).Replace('\\', '/');
                if (!metaGuids.TryGetValue(rel, out var guid) || !seenCsGuids.Add(guid))
                    continue;

                var relFromScripts = Path.GetRelativePath(scriptsDir, cs).Replace('\\', '/');
                var slash = relFromScripts.IndexOf('/');
                var asm = slash > 0 ? relFromScripts[..slash] : relFromScripts;

                var stem = Path.GetFileNameWithoutExtension(cs);
                var (ns, cls) = ParsePrimaryScriptType(File.ReadAllText(cs), stem, parseOptions);
                var full = string.IsNullOrEmpty(ns) ? cls : $"{ns}.{cls}";

                rows.Add(new UnityScriptRow(guid, UnityMonoScriptId.ScriptFileId, asm, ns, cls, full, rel));
                lookup[(guid, UnityMonoScriptId.ScriptFileId)] = full;
            }
        }

        var il2CppTypes = LoadIl2CppTypes(il2CppDbPath);

        var pluginsDir = Path.Combine(exportedProjectRoot, "Assets", "Plugins");
        if (Directory.Exists(pluginsDir))
        {
            foreach (var dll in Directory.EnumerateFiles(pluginsDir, "*.dll", SearchOption.AllDirectories)
                         .OrderBy(p => p, StringComparer.Ordinal))
            {
                var rel = Path.GetRelativePath(exportedProjectRoot, dll).Replace('\\', '/');
                if (!metaGuids.TryGetValue(rel, out var guid))
                    continue;

                var fileName = Path.GetFileName(dll);
                var asm = Path.GetFileNameWithoutExtension(dll);
                var typeList = il2CppTypes.TryGetValue(fileName, out var fromDb) && fromDb.Count > 0
                    ? fromDb
                    : ReadDotNetTypeDefs(dll);

                var seenFileIds = new HashSet<long>();
                foreach (var (ns, name) in typeList)
                {
                    if (string.IsNullOrEmpty(name) || name.StartsWith('<'))
                        continue;

                    long fid = UnityMonoScriptId.ComputeDllFileId(ns, name);
                    if (!seenFileIds.Add(fid))
                        continue;

                    var full = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
                    rows.Add(new UnityScriptRow(guid, fid, asm, ns, name, full, rel));
                    lookup[(guid, fid)] = full;
                }
            }
        }

        return (rows, lookup);
    }

    private static (string Namespace, string Name) ParsePrimaryScriptType(
        string sourceText,
        string fallbackStem,
        CSharpParseOptions parseOptions)
    {
        var root = CSharpSyntaxTree.ParseText(sourceText, parseOptions).GetRoot();
        (string Namespace, string Name)? first = null;
        foreach (var (_, ns, name, _) in RoslynSymbolHelper.EnumerateTopLevelTypeDeclarations(root))
        {
            if (string.Equals(name, fallbackStem, StringComparison.Ordinal))
                return (ns, name);
            first ??= (ns, name);
        }

        return first ?? (string.Empty, fallbackStem);
    }

    public static List<(string Namespace, string Name)> ReadDotNetTypeDefs(string dllPath)
    {
        try
        {
            using var stream = File.OpenRead(dllPath);
            using var peReader = new PEReader(stream);
            if (!peReader.HasMetadata)
                return [];

            var mdReader = peReader.GetMetadataReader();
            var result = new List<(string Namespace, string Name)>(mdReader.TypeDefinitions.Count);
            foreach (var handle in mdReader.TypeDefinitions)
            {
                var td = mdReader.GetTypeDefinition(handle);
                result.Add((mdReader.GetString(td.Namespace), mdReader.GetString(td.Name)));
            }

            return result;
        }
        catch (BadImageFormatException)
        {
            return [];
        }
    }

    private static Dictionary<string, List<(string Namespace, string Name)>> LoadIl2CppTypes(string? il2CppDbPath)
    {
        var result = new Dictionary<string, List<(string Namespace, string Name)>>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(il2CppDbPath) || !File.Exists(il2CppDbPath))
            return result;

        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = il2CppDbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT image, namespace, name FROM types";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var image = reader.GetString(0);
            var ns = reader.GetString(1);
            var name = reader.GetString(2);
            if (!result.TryGetValue(image, out var list))
            {
                list = [];
                result[image] = list;
            }

            list.Add((ns, name));
        }

        return result;
    }
}
