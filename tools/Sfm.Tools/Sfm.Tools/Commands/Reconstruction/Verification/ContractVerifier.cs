using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.Data.Sqlite;

namespace Sfm.Tools.Commands.Reconstruction.Verification;

internal static partial class ContractVerifier
{
    public static (Dictionary<string, long> MethodSizes, HashSet<string> PureNoopMethods, HashSet<long> NativeAddresses)
        LoadMethodMetadata(
            string gameAssemblyPath,
            string dbPath,
            string fullType,
            string assembly = "Assembly-CSharp")
    {
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        var allNoopCandidates = new Dictionary<string, bool>(StringComparer.Ordinal);
        var nativeAddresses = new HashSet<long>();
        using var con = OpenReadOnly(dbPath);

        var typeId = FindTypeId(con, fullType, assembly);

        using var gaStream = File.OpenRead(gameAssemblyPath);
        using var pe = new PEReader(gaStream);
        var peSections = pe.PEHeaders.SectionHeaders;

        using var cmd = con.CreateCommand();
        cmd.CommandText = """
                          SELECT dm.declaration, dm.rva, fr.start_rva, fr.end_rva, dm.va
                          FROM dump_methods dm
                          LEFT JOIN function_ranges fr ON dm.rva IS NOT NULL AND fr.start_rva <= dm.rva AND dm.rva < fr.end_rva
                          WHERE dm.type_id = $tid
                          """;
        cmd.Parameters.AddWithValue("$tid", typeId);
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                if (!reader.IsDBNull(4))
                    nativeAddresses.Add(reader.GetInt64(4));

                var decl = reader.GetString(0);
                var parsed = ParseMethodSignature(decl);
                if (parsed is null) continue;
                var key = $"{parsed.Value.Name}/{parsed.Value.ParamCount}";

                if (!reader.IsDBNull(2) && !reader.IsDBNull(3))
                {
                    var size = reader.GetInt64(3) - reader.GetInt64(2);
                    sizes[key] = sizes.TryGetValue(key, out var prev) ? Math.Min(prev, size) : size;
                }

                if (!reader.IsDBNull(1) && parsed.Value.Name is not (".ctor" or ".cctor"))
                {
                    var rva = reader.GetInt64(1);
                    var isNoop = IsImmediateRetAtRva(gaStream, peSections, rva);
                    allNoopCandidates[key] = allNoopCandidates.TryGetValue(key, out var prevNoop)
                        ? (prevNoop && isNoop)
                        : isNoop;
                }
                else
                {
                    allNoopCandidates[key] = false;
                }
            }
        }

        AddNestedNativeAddresses(con, typeId, nativeAddresses);
        if (nativeAddresses.Count == 0)
            AddGenericInstantiationAddresses(con, fullType, nativeAddresses);
        var pureNoops = allNoopCandidates.Where(kv => kv.Value).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
        return (sizes, pureNoops, nativeAddresses);
    }

    private static void AddGenericInstantiationAddresses(SqliteConnection connection, string fullType, HashSet<long> addresses)
    {
        var stripped = TypeNameHelper.StripGenericArgs(fullType);
        using var command = connection.CreateCommand();
        command.CommandText = """
                              SELECT DISTINCT va
                              FROM script_methods
                              WHERE va IS NOT NULL
                                AND (instr(name, $genericPrefix) = 1
                                     OR instr(name, $nestedPrefix) = 1
                                     OR instr(name, $memberPrefix) = 1)
                              """;
        command.Parameters.AddWithValue("$genericPrefix", stripped + "<");
        command.Parameters.AddWithValue("$nestedPrefix", stripped + ".");
        command.Parameters.AddWithValue("$memberPrefix", stripped + "$$");
        using var reader = command.ExecuteReader();
        while (reader.Read())
            addresses.Add(reader.GetInt64(0));
    }

    private static void AddNestedNativeAddresses(SqliteConnection connection, long typeId, HashSet<long> addresses)
    {
        // Il2CppDumper emits unnamespaced nested declarations directly before the enclosing type.
        // A few other nested declarations carry a namespace or the full enclosing name instead.
        using var command = connection.CreateCommand();
        command.CommandText = """
                              WITH target AS (
                                  SELECT id, image, namespace, name FROM types WHERE id = $id
                              ), boundary AS (
                                  SELECT max(t.id) AS id FROM types t, target
                                  WHERE t.image = target.image AND t.id < target.id
                                      AND (t.namespace != '' OR instr(t.name, target.name || '.') != 1)
                              )
                              SELECT DISTINCT m.va
                              FROM target, boundary, types t JOIN dump_methods m ON m.type_id = t.id
                              WHERE m.va IS NOT NULL AND t.image = target.image AND (
                                  (t.namespace = '' AND t.id > coalesce(boundary.id, 0) AND t.id < target.id
                                      AND instr(t.name, target.name || '.') = 1)
                                  OR (t.namespace = target.namespace AND instr(t.name, target.name || '.') = 1)
                                  OR (t.namespace = '' AND target.namespace != ''
                                      AND instr(t.name, target.namespace || '.' || target.name || '.') = 1)
                              )
                              """;
        command.Parameters.AddWithValue("$id", typeId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            addresses.Add(reader.GetInt64(0));
    }

    public static List<string> Verify(string repoRoot, string dbPath, string fullType, CSharpCompilation compilation,
        SyntaxTree syntaxTree, string assembly = "Assembly-CSharp")
    {
        var mismatches = new List<string>();
        var symbol = compilation.Assembly.GetTypeByMetadataName(TypeNameHelper.ToMetadataName(fullType));
        if (symbol is null)
        {
            mismatches.Add($"Type '{fullType}' not found in candidate compilation (check namespace and class name).");
            return mismatches;
        }

        using var con = OpenReadOnly(dbPath);
        var typeId = FindTypeId(con, fullType, assembly);

        var dbDir = Path.GetDirectoryName(dbPath) ?? Path.Combine(repoRoot, "extracted", "il2cpp-metadata", "output");
        var dumpPath = Path.Combine(dbDir, "dump.cs");
        var dumpLines = File.Exists(dumpPath) ? File.ReadAllLines(dumpPath) : [];

        var candidateFieldsByName = symbol.GetMembers()
            .OfType<IFieldSymbol>()
            .GroupBy(f => f.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var candidatePropsByName = symbol.GetMembers()
            .OfType<IPropertySymbol>()
            .GroupBy(p => p.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var candidateEventsByName = symbol.GetMembers()
            .OfType<IEventSymbol>()
            .GroupBy(e => e.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var serializedBackingProps = new HashSet<string>(StringComparer.Ordinal);
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = "SELECT name, declaration, dump_line FROM fields WHERE type_id = $tid";
            cmd.Parameters.AddWithValue("$tid", typeId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var fname = reader.GetString(0);
                var decl = reader.GetString(1);
                var dumpLine = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);

                var backingMatch = BackingFieldRegex().Match(fname);
                if (backingMatch.Success)
                {
                    var propName = backingMatch.Groups[1].Value;
                    if (HasSerializeFieldInDump(dumpLines, dumpLine))
                        serializedBackingProps.Add(propName);
                    if (!candidatePropsByName.ContainsKey(propName) && !candidateFieldsByName.ContainsKey(fname))
                        mismatches.Add($"Missing property '{propName}' (backing field '{fname}').");
                }
                else if (!fname.StartsWith("<", StringComparison.Ordinal) &&
                         !fname.StartsWith("$", StringComparison.Ordinal) &&
                         !fname.StartsWith("CS$<>", StringComparison.Ordinal))
                {
                    if (!candidateFieldsByName.ContainsKey(fname))
                    {
                        if (!candidateEventsByName.ContainsKey(fname))
                            mismatches.Add($"Missing field '{fname}' ({decl}).");
                    }
                }
            }
        }

        // Verify all non-compiler-generated custom attributes (plus [Serializable] / [NonSerialized])
        // against the reference Cpp2IL assembly metadata, including auto-property [field: ...] attributes.
        AttributeContractVerifier.Verify(repoRoot, assembly, fullType, symbol, mismatches);

        // Detect private-setter auto-properties that are read inside Candidate.cs without ever being assigned
        VerifyPrivateSetterAssignments(symbol, compilation, syntaxTree, serializedBackingProps, mismatches);

        var candidateMethods = new HashSet<(string Name, int ParamCount)>();
        foreach (var m in symbol.GetMembers().OfType<IMethodSymbol>())
        {
            if (m.MethodKind is not (
                MethodKind.Ordinary
                or MethodKind.Constructor
                or MethodKind.DelegateInvoke
                or MethodKind.PropertyGet
                or MethodKind.PropertySet
                or MethodKind.EventAdd
                or MethodKind.EventRemove
                or MethodKind.UserDefinedOperator
                or MethodKind.Conversion
                or MethodKind.Destructor
                or MethodKind.ExplicitInterfaceImplementation))
            {
                continue;
            }

            candidateMethods.Add((m.Name, m.Parameters.Length));
            if (m.MethodKind == MethodKind.ExplicitInterfaceImplementation)
            {
                var dot = m.Name.LastIndexOf('.');
                if (dot >= 0)
                    candidateMethods.Add((m.Name[(dot + 1)..], m.Parameters.Length));
            }
        }

        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = "SELECT declaration FROM dump_methods WHERE type_id = $tid";
            cmd.Parameters.AddWithValue("$tid", typeId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var decl = reader.GetString(0);
                var parsed = ParseMethodSignature(decl);
                if (parsed is null) continue;
                var (mName, paramCount) = parsed.Value;
                var lastDot = mName.LastIndexOf('.');
                var memberName = lastDot >= 0 ? mName[(lastDot + 1)..] : mName;
                if (mName == ".cctor" || memberName.Contains('<') || memberName.Contains('>'))
                    continue;
                if (!candidateMethods.Contains((mName, paramCount)) &&
                    !(lastDot > 0 && candidateMethods.Contains((memberName, paramCount))))
                {
                    mismatches.Add($"Missing method '{mName}' with {paramCount} parameter(s) ({decl}).");
                }
            }
        }

        return mismatches;
    }

    private static SqliteConnection OpenReadOnly(string dbPath)
    {
        var con = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
        }.ToString());
        con.Open();
        return con;
    }

    private static long FindTypeId(SqliteConnection con, string fullType, string assembly = "Assembly-CSharp")
    {
        var dot = fullType.LastIndexOf('.');
        var ns = dot >= 0 ? fullType[..dot] : "";
        var name = dot >= 0 ? fullType[(dot + 1)..] : fullType;
        var image = $"{assembly}.dll";

        using var cmd = con.CreateCommand();
        cmd.CommandText =
            "SELECT id FROM types WHERE image = $image AND namespace = $ns AND name = $name";
        cmd.Parameters.AddWithValue("$image", image);
        cmd.Parameters.AddWithValue("$ns", ns);
        cmd.Parameters.AddWithValue("$name", name);
        var val = cmd.ExecuteScalar();
        return val is long id
            ? id
            : throw new InvalidDataException($"Type '{fullType}' not found in {assembly} metadata.");
    }

    private static (string Name, int ParamCount)? ParseMethodSignature(string decl)
    {
        var open = decl.IndexOf('(');
        var close = decl.LastIndexOf(')');
        if (open <= 0 || close < open) return null;

        var prefix = decl[..open].Trim();
        var space = prefix.LastIndexOf(' ');
        var name = space >= 0 ? prefix[(space + 1)..] : prefix;
        var lastDot = name.LastIndexOf('.');
        var genSearchStart = lastDot >= 0 ? lastDot + 1 : 0;
        var gen = name.IndexOf('<', genSearchStart);
        if (gen > genSearchStart)
            name = name[..gen];

        var args = decl[(open + 1)..close].Trim();
        if (string.IsNullOrEmpty(args))
            return (name, 0);

        var depth = 0;
        var count = 1;
        foreach (var c in args)
        {
            if (c is '<' or '(' or '[') depth++;
            else if (c is '>' or ')' or ']') depth--;
            else if (c == ',' && depth == 0) count++;
        }

        return (name, count);
    }

    private static bool HasSerializeFieldInDump(string[] dumpLines, int dumpLine1Based)
    {
        if (dumpLines.Length == 0 || dumpLine1Based <= 1 || dumpLine1Based > dumpLines.Length)
            return false;
        for (var idx = dumpLine1Based - 2; idx >= Math.Max(0, dumpLine1Based - 6); idx--)
        {
            var trimmed = dumpLines[idx].Trim();
            if (!trimmed.StartsWith("[", StringComparison.Ordinal))
                break;
            if (trimmed.Contains("SerializeField", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static void VerifyPrivateSetterAssignments(
        INamedTypeSymbol targetSymbol,
        CSharpCompilation compilation,
        SyntaxTree syntaxTree,
        HashSet<string> serializedBackingProps,
        List<string> mismatches)
    {
        var model = compilation.GetSemanticModel(syntaxTree);
        var root = syntaxTree.GetRoot();
        var readProps = new HashSet<IPropertySymbol>(SymbolEqualityComparer.Default);
        var writtenProps = new HashSet<IPropertySymbol>(SymbolEqualityComparer.Default);

        foreach (var idNode in root.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (model.GetSymbolInfo(idNode).Symbol is not IPropertySymbol prop)
                continue;
            if (!SymbolEqualityComparer.Default.Equals(prop.ContainingType, targetSymbol))
                continue;

            var parent = idNode.Parent;
            if (parent is MemberAccessExpressionSyntax ma && ma.Name == idNode)
                parent = ma.Parent;

            var isWrite = (parent is AssignmentExpressionSyntax assign && assign.Left.Span.Contains(idNode.Span))
                          || parent is PrefixUnaryExpressionSyntax
                          {
                              RawKind: (int)SyntaxKind.PreIncrementExpression
                              or (int)SyntaxKind.PreDecrementExpression,
                          }
                          || parent is PostfixUnaryExpressionSyntax
                          {
                              RawKind: (int)SyntaxKind.PostIncrementExpression
                              or (int)SyntaxKind.PostDecrementExpression,
                          };

            if (isWrite) writtenProps.Add(prop);
            else readProps.Add(prop);
        }

        foreach (var prop in targetSymbol.GetMembers().OfType<IPropertySymbol>())
        {
            if (prop.SetMethod is not { DeclaredAccessibility: Accessibility.Private, })
                continue;
            // Auto-property check: compiler-generated backing field exists on targetSymbol
            var backingField = targetSymbol.GetMembers().OfType<IFieldSymbol>()
                .FirstOrDefault(f => f.IsImplicitlyDeclared && SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, prop));
            if (backingField is null)
                continue;

            // Unity-serialized auto-properties ([field: SerializeField]) or initialized properties need no C# assignment.
            if (serializedBackingProps.Contains(prop.Name) ||
                backingField.GetAttributes().Any(a =>
                    string.Equals(a.AttributeClass?.Name, "SerializeField", StringComparison.Ordinal)) ||
                prop.DeclaringSyntaxReferences.Any(r =>
                    r.GetSyntax() is PropertyDeclarationSyntax { Initializer: not null, }))
            {
                continue;
            }

            if (readProps.Contains(prop) && !writtenProps.Contains(prop))
            {
                mismatches.Add(
                    $"Auto-property '{prop.Name}' has a private setter and is read, but is never assigned anywhere in Candidate.cs (check native writes to '<{prop.Name}>k__BackingField').");
            }
        }
    }

    private static bool IsImmediateRetAtRva(FileStream fs, IEnumerable<SectionHeader> sections, long rva)
    {
        if (rva <= 0)
            return false;

        Span<byte> instruction = stackalloc byte[3];
        foreach (var s in sections)
        {
            if (rva >= s.VirtualAddress && rva < (long)s.VirtualAddress + s.SizeOfRawData)
            {
                fs.Position = s.PointerToRawData + (rva - s.VirtualAddress);
                var available = (int)Math.Min(instruction.Length, s.VirtualAddress + (long)s.SizeOfRawData - rva);
                var read = fs.ReadAtLeast(instruction[..available], available, false);
                return instruction[..read] is [0xC3, ..,] or [0xF3, 0xC3, ..,] or [0xC2, 0x00, 0x00,];
            }
        }

        return false;
    }

    [GeneratedRegex("^<([^>]+)>k__BackingField$")]
    private static partial Regex BackingFieldRegex();
}
