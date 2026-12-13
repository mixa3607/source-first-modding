using System.Security.Cryptography;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Metadata.Tables;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Commands.Reconstruction.Verification;

internal static class CandidateCompiler
{
    public const string CandidateAssemblyName = "ReconstructCandidate";
    public const string ShadowedNamespace = "__TargetShadowed";
    public const string ShadowedTypePrefix = "__Shadowed_";

    public static string GetShadowedFullName(string fullType)
    {
        var stripped = TypeNameHelper.StripGenericArgs(fullType);
        var shortName = stripped.Contains('.')
            ? stripped[(stripped.LastIndexOf('.') + 1)..]
            : stripped;
        return $"{ShadowedNamespace}.{ShadowedTypePrefix}{shortName}";
    }

    public static (CSharpCompilation Compilation, SyntaxTree Tree, List<string> CompileErrors) Compile(
        string repoRoot, string sourceText, string fullType, ILogger logger, string assembly = "Assembly-CSharp",
        string? cpp2ilOutputDir = null, bool allowUnsafe = false)
    {
        var metadataName = TypeNameHelper.ToMetadataName(fullType);
        var refDir = cpp2ilOutputDir ?? Path.Combine(repoRoot, "extracted", "cpp2il", "output");
        var cacheDir = Path.Combine(repoRoot, "tools", "Sfm.Tools", ".cache", "reconstruction", "references");
        var references = BuildReferences(refDir, cacheDir, metadataName, assembly, logger);
        var syntaxTree = CSharpSyntaxTree.ParseText(sourceText, new CSharpParseOptions(LanguageVersion.CSharp14));
        var compilation = CSharpCompilation.Create(
            CandidateAssemblyName,
            [syntaxTree,],
            references,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                allowUnsafe: allowUnsafe,
                metadataImportOptions: MetadataImportOptions.Internal,
                assemblyIdentityComparer: DesktopAssemblyIdentityComparer.Default));

        var errors = new List<string>();
        var shortMetadataName = metadataName.Contains('.')
            ? metadataName[(metadataName.LastIndexOf('.') + 1)..]
            : metadataName;
        var shadowedTypeName = $"{ShadowedTypePrefix}{shortMetadataName}";
        var shadowedSimpleName = shadowedTypeName.Contains('`')
            ? shadowedTypeName[..shadowedTypeName.IndexOf('`')]
            : shadowedTypeName;
        var shadowedPrefix = $"{ShadowedNamespace}.{shadowedSimpleName}";
        SemanticModel? semanticModel = null;

        foreach (var diag in compilation.GetDiagnostics())
        {
            if (diag.Severity != DiagnosticSeverity.Error)
                continue;

            var msg = diag.GetMessage();
            if (diag.Id is "CS0266" or "CS0029" or "CS0030" or "CS1503" or "CS0019" or "CS1593" or "CS1662" or "CS0411")
            {
                if (msg.Contains(shadowedPrefix, StringComparison.Ordinal) ||
                    msg.Contains(shadowedSimpleName, StringComparison.Ordinal))
                {
                    continue;
                }

                if (diag.Id is "CS0029" or "CS0266" && diag.Location.IsInSource)
                {
                    semanticModel ??= compilation.GetSemanticModel(syntaxTree);
                    if (InvolvesShadowedHierarchy(semanticModel, syntaxTree, diag.Location.SourceSpan, shadowedTypeName))
                        continue;
                }
            }

            var span = diag.Location.GetLineSpan();
            var lineNum = span.IsValid ? span.StartLinePosition.Line + 1 : 0;
            var colNum = span.IsValid ? span.StartLinePosition.Character + 1 : 0;
            errors.Add($"line {lineNum}:{colNum} {diag.Id}: {msg}");
        }

        return (compilation, syntaxTree, errors);
    }

    private static bool InvolvesShadowedHierarchy(
        SemanticModel model,
        SyntaxTree tree,
        Microsoft.CodeAnalysis.Text.TextSpan span,
        string shadowedTypeName)
    {
        var node = tree.GetRoot().FindNode(span, getInnermostNodeForTie: true);
        for (var current = node; current is not null; current = current.Parent)
        {
            var info = model.GetTypeInfo(current);
            if (ReferencesShadowedType(info.Type, shadowedTypeName) ||
                ReferencesShadowedType(info.ConvertedType, shadowedTypeName))
            {
                return true;
            }

            if (current is Microsoft.CodeAnalysis.CSharp.Syntax.StatementSyntax)
                break;
        }

        return false;
    }

    private static bool ReferencesShadowedType(ITypeSymbol? type, string shadowedTypeName)
    {
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (string.Equals(current.MetadataName, shadowedTypeName, StringComparison.Ordinal) &&
                string.Equals(current.ContainingNamespace?.ToDisplayString(), ShadowedNamespace, StringComparison.Ordinal))
            {
                return true;
            }

            if (current.ContainingType is not null && ReferencesShadowedType(current.ContainingType, shadowedTypeName))
                return true;
        }

        return false;
    }

    private static List<MetadataReference> BuildReferences(string refDir, string cacheDir,
        string targetFullType, string assembly, ILogger logger)
    {
        var targetImage = $"{assembly}.dll";
        if (!File.Exists(Path.Combine(refDir, targetImage)))
            throw new FileNotFoundException($"Missing reference assembly '{targetImage}' under '{refDir}'.");

        cacheDir = Path.Combine(cacheDir, $"{DummyDllMetadataPatcher.PatcherVersion}-{typeof(ModuleDefinition).Assembly.GetName().Version}");
        Directory.CreateDirectory(cacheDir);
        var cachedNames = Directory.GetFiles(cacheDir).Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);
        var refs = new List<MetadataReference>();

        foreach (var dllPath in Directory.EnumerateFiles(refDir, "*.dll"))
        {
            var fileName = Path.GetFileName(dllPath);
            using var source = File.OpenRead(dllPath);
            var stamp = Convert.ToHexString(SHA256.HashData(source));
            var stem = Path.GetFileNameWithoutExtension(fileName);

            if (string.Equals(fileName, targetImage, StringComparison.OrdinalIgnoreCase))
            {
                var baseName = $"{assembly}.ivt.{stamp}.dll";
                var basePath = Path.Combine(cacheDir, baseName);
                ModuleDefinition module;
                if (cachedNames.Contains(baseName))
                {
                    module = ModuleDefinition.FromFile(basePath);
                }
                else
                {
                    module = ModuleDefinition.FromFile(dllPath);
                    GrantInternalsVisibility(module, CandidateAssemblyName);
                    DummyDllMetadataPatcher.RestoreMissingDefaultMembers(module);
                    WriteReference(module, basePath);
                }

                ShadowTargetType(module, targetFullType, targetImage);
                using var ms = new MemoryStream();
                module.Write(ms);
                refs.Add(MetadataReference.CreateFromImage(ms.ToArray()));
                continue;
            }

            var cachedDllName = $"{stem}.{stamp}.dll";
            var cachedDll = Path.Combine(cacheDir, cachedDllName);
            var unchangedName = $"{stem}.{stamp}.orig";

            if (cachedNames.Contains(cachedDllName))
            {
                refs.Add(MetadataReference.CreateFromFile(cachedDll));
                continue;
            }

            if (cachedNames.Contains(unchangedName))
            {
                refs.Add(MetadataReference.CreateFromFile(dllPath));
                continue;
            }

            var otherModule = ModuleDefinition.FromFile(dllPath);
            var modified = DummyDllMetadataPatcher.PatchCandidateReference(otherModule);

            if (modified)
            {
                WriteReference(otherModule, cachedDll);
                refs.Add(MetadataReference.CreateFromFile(cachedDll));
            }
            else
            {
                var unchanged = Path.Combine(cacheDir, unchangedName);
                try
                {
                    using var marker = File.Open(unchanged, FileMode.CreateNew, FileAccess.Write);
                }
                catch (IOException) when (File.Exists(unchanged))
                {
                    // Another check has already recorded this unchanged reference.
                }

                refs.Add(MetadataReference.CreateFromFile(dllPath));
            }
        }

        logger.LogDebug("Loaded {Count} assembly references", refs.Count);
        return refs;
    }

    private static void WriteReference(ModuleDefinition module, string path)
    {
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            module.Write(temporaryPath);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private static void ShadowTargetType(ModuleDefinition module, string fullType, string targetImage)
    {
        foreach (var t in module.TopLevelTypes)
        {
            if (!string.Equals(t.FullName, fullType, StringComparison.Ordinal))
                continue;

            t.Namespace = ShadowedNamespace;
            t.Name = $"{ShadowedTypePrefix}{t.Name}";
            // A C# class always has access to its own private members on other instances of itself
            // (e.g. singleton references like AssetReferencer.Instance.MAction.actions).
            ExposeTargetOwnMembers(t);
            return;
        }

        throw new InvalidDataException($"Type '{fullType}' not found in recovered {targetImage}.");
    }

    private static void ExposeTargetOwnMembers(TypeDefinition type)
    {
        foreach (var f in type.Fields)
        {
            var name = f.Name?.Value ?? "";
            if (name.StartsWith('<') || name.StartsWith('$'))
                continue;
            f.Attributes = (f.Attributes & ~FieldAttributes.FieldAccessMask) | FieldAttributes.Public;
        }

        foreach (var m in type.Methods)
        {
            var name = m.Name?.Value ?? "";
            if (name.StartsWith('<') || name.StartsWith('$'))
                continue;
            m.Attributes = (m.Attributes & ~MethodAttributes.MemberAccessMask) | MethodAttributes.Public;
        }

        foreach (var nested in type.NestedTypes)
        {
            var name = nested.Name?.Value ?? "";
            if (name.StartsWith('<') || name.StartsWith('$'))
                continue;
            nested.Attributes = (nested.Attributes & ~TypeAttributes.VisibilityMask) | TypeAttributes.NestedPublic;
            ExposeTargetOwnMembers(nested);
        }
    }

    private static void GrantInternalsVisibility(ModuleDefinition module, string friendAssemblyName)
    {
        // The candidate represents code in Assembly-CSharp. Grant friend assembly access instead of
        // widening internal members to public, so internal overrides preserve original visibility.
        if (module.Assembly is null)
            return;

        var alreadyGranted = module.Assembly.CustomAttributes.Any(ca =>
            string.Equals(ca.Constructor?.DeclaringType?.FullName,
                "System.Runtime.CompilerServices.InternalsVisibleToAttribute", StringComparison.Ordinal)
            && ca.Signature?.FixedArguments.Count == 1
            && string.Equals(ca.Signature.FixedArguments[0].Element?.ToString(),
                friendAssemblyName, StringComparison.Ordinal));
        if (alreadyGranted)
            return;

        var factory = module.CorLibTypeFactory;
        var attrRef = factory.CorLibScope.CreateTypeReference(
            "System.Runtime.CompilerServices", "InternalsVisibleToAttribute");
        var ctorRef = attrRef.CreateMemberReference(
            ".ctor", MethodSignature.CreateInstance(factory.Void, [factory.String,]));
        var sig = new CustomAttributeSignature(
            new CustomAttributeArgument(factory.String, friendAssemblyName));
        module.Assembly.CustomAttributes.Add(new CustomAttribute(ctorRef, sig));
    }
}
