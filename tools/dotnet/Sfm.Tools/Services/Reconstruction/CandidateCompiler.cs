using System.Security.Cryptography;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Reconstruction;

internal sealed class CandidateCompiler(ILogger<CandidateCompiler> logger)
{
    private readonly ILogger<CandidateCompiler> _logger = logger;

    public (CSharpCompilation Compilation, SyntaxTree Tree, List<string> CompileErrors) Compile(
        string refDir,
        string cacheDir,
        string sourceText,
        string fullType,
        string assembly = "Assembly-CSharp",
        bool allowUnsafe = false,
        LanguageVersion languageVersion = LanguageVersion.CSharp9)
    {
        var metadataName = TypeNameHelper.ToMetadataName(fullType);
        var references = BuildReferences(refDir, cacheDir, metadataName, assembly);
        var syntaxTree = CSharpSyntaxTree.ParseText(sourceText, new CSharpParseOptions(languageVersion));
        var compilation = CSharpCompilation.Create(
            assembly,
            [syntaxTree,],
            references,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                allowUnsafe: allowUnsafe,
                metadataImportOptions: MetadataImportOptions.Internal,
                assemblyIdentityComparer: DesktopAssemblyIdentityComparer.Default));

        var errors = new List<string>();
        foreach (var diag in compilation.GetDiagnostics())
        {
            if (diag.Severity != DiagnosticSeverity.Error)
                continue;

            var span = diag.Location.GetLineSpan();
            var lineNum = span.IsValid ? span.StartLinePosition.Line + 1 : 0;
            var colNum = span.IsValid ? span.StartLinePosition.Character + 1 : 0;
            errors.Add($"line {lineNum}:{colNum} {diag.Id}: {diag.GetMessage()}");
        }

        return (compilation, syntaxTree, errors);
    }

    private List<MetadataReference> BuildReferences(
        string refDir,
        string cacheDir,
        string targetFullType,
        string assembly)
    {
        var targetImage = $"{assembly}.dll";
        if (!File.Exists(Path.Combine(refDir, targetImage)))
            throw new FileNotFoundException($"Missing reference assembly '{targetImage}' under '{refDir}'.");

        cacheDir = Path.Combine(cacheDir, $"{DummyDllMetadataPatcher.PatcherVersion}-{typeof(ModuleDefinition).Assembly.GetName().Version}");
        Directory.CreateDirectory(cacheDir);
        var cachedNames = Directory.GetFiles(cacheDir).Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);

        var refs = new List<MetadataReference>();
        var loadedAssemblyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var bclPath in RoslynReferenceLoader.ResolveBclReferenceAssemblies())
        {
            var full = Path.GetFullPath(bclPath);
            var asmName = Path.GetFileNameWithoutExtension(full);
            if (!string.Equals(asmName, assembly, StringComparison.OrdinalIgnoreCase) && loadedAssemblyNames.Add(asmName))
                refs.Add(MetadataReference.CreateFromFile(full));
        }

        foreach (var dllPath in Directory.EnumerateFiles(refDir, "*.dll"))
        {
            var fileName = Path.GetFileName(dllPath);
            var stem = Path.GetFileNameWithoutExtension(fileName);

            if (string.Equals(fileName, targetImage, StringComparison.OrdinalIgnoreCase))
            {
                using var targetSource = File.OpenRead(dllPath);
                var targetStamp = Convert.ToHexString(SHA256.HashData(targetSource));
                var baseName = $"{assembly}.base.{targetStamp}.dll";
                var basePath = Path.Combine(cacheDir, baseName);
                ModuleDefinition module;
                if (cachedNames.Contains(baseName))
                {
                    module = ModuleDefinition.FromFile(basePath);
                }
                else
                {
                    module = ModuleDefinition.FromFile(dllPath);
                    DummyDllMetadataPatcher.PatchReference(module);
                    ClearMethodBodies(module);
                    WriteReference(module, basePath);
                }

                StripTargetTypeToNetModule(module, targetFullType, targetImage);
                using var ms = new MemoryStream();
                module.Write(ms);
                refs.Add(ModuleMetadata.CreateFromImage(ms.ToArray()).GetReference());
                loadedAssemblyNames.Add(stem);
                continue;
            }

            if (stem.StartsWith("System.Private.", StringComparison.OrdinalIgnoreCase) || !loadedAssemblyNames.Add(stem))
                continue;

            using var source = File.OpenRead(dllPath);
            var stamp = Convert.ToHexString(SHA256.HashData(source));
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
            var modified = DummyDllMetadataPatcher.PatchReference(otherModule);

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

        _logger.LogDebug("Loaded {Count} assembly references", refs.Count);
        return refs;
    }

    private static void WriteReference(ModuleDefinition module, string path) =>
        FileOps.WriteAtomic(path, module.Write);

    private static void ClearMethodBodies(ModuleDefinition module)
    {
        module.ManagedEntryPoint = null;
        foreach (var type in module.GetAllTypes())
        {
            foreach (var method in type.Methods)
                method.CilMethodBody = null;
        }
    }

    /// <summary>
    /// Converts the target assembly module into a compile-time <c>.netmodule</c> belonging to the same
    /// Roslyn compilation, removes <paramref name="fullType"/>, and redirects all in-module references
    /// to <paramref name="fullType"/> (and its nested types) to <see cref="TypeReference"/>s resolved
    /// against the compilation's source module.
    /// </summary>
    private static void StripTargetTypeToNetModule(ModuleDefinition module, string fullType, string targetImage)
    {
        var target = module.TopLevelTypes.FirstOrDefault(t => string.Equals(t.FullName, fullType, StringComparison.Ordinal));
        if (target is null)
            throw new InvalidDataException($"Type '{fullType}' not found in recovered {targetImage}.");

        var selfModuleRef = new ModuleReference(module.Name);
        module.ModuleReferences.Add(selfModuleRef);

        var typeMap = new Dictionary<ITypeDefOrRef, ITypeDefOrRef>();
        BuildTypeReferenceMap(module, target, selfModuleRef, typeMap);

        ITypeDefOrRef RewriteTypeDefOrRef(ITypeDefOrRef td) => td switch
        {
            TypeSpecification ts when ts.Signature is not null => new TypeSpecification(RewriteSignature(ts.Signature)),
            _ when typeMap.TryGetValue(td, out var mapped) => mapped,
            _ => td,
        };

        TypeSignature RewriteSignature(TypeSignature sig) => sig switch
        {
            TypeDefOrRefSignature t => new TypeDefOrRefSignature(RewriteTypeDefOrRef(t.Type), t.IsValueType),
            SzArrayTypeSignature a => new SzArrayTypeSignature(RewriteSignature(a.BaseType)),
            ArrayTypeSignature a => RewriteArraySignature(a),
            ByReferenceTypeSignature b => new ByReferenceTypeSignature(RewriteSignature(b.BaseType)),
            PointerTypeSignature p => new PointerTypeSignature(RewriteSignature(p.BaseType)),
            PinnedTypeSignature p => new PinnedTypeSignature(RewriteSignature(p.BaseType)),
            CustomModifierTypeSignature c => new CustomModifierTypeSignature(
                RewriteTypeDefOrRef(c.ModifierType), c.IsRequired, RewriteSignature(c.BaseType)),
            GenericInstanceTypeSignature g => new GenericInstanceTypeSignature(
                RewriteTypeDefOrRef(g.GenericType), g.IsValueType, g.TypeArguments.Select(RewriteSignature).ToArray()),
            FunctionPointerTypeSignature fp => new FunctionPointerTypeSignature(RewriteMethodSignature(fp.Signature)),
            _ => sig,
        };

        ArrayTypeSignature RewriteArraySignature(ArrayTypeSignature a)
        {
            var next = new ArrayTypeSignature(RewriteSignature(a.BaseType));
            foreach (var d in a.Dimensions)
                next.Dimensions.Add(d);
            return next;
        }

        MethodSignature RewriteMethodSignature(MethodSignature sig)
        {
            var next = new MethodSignature(
                sig.Attributes,
                RewriteSignature(sig.ReturnType),
                sig.ParameterTypes.Select(RewriteSignature))
            {
                GenericParameterCount = sig.GenericParameterCount,
            };
            foreach (var sentinel in sig.SentinelParameterTypes)
                next.SentinelParameterTypes.Add(RewriteSignature(sentinel));
            return next;
        }

        IMethodDefOrRef RewriteMethodDefOrRef(IMethodDefOrRef mref)
        {
            if (mref is MethodDefinition md && md.DeclaringType is not null &&
                typeMap.TryGetValue(md.DeclaringType, out var mappedOwner) && md.Signature is not null)
            {
                return new MemberReference(mappedOwner, md.Name, RewriteMethodSignature(md.Signature));
            }

            if (mref is MemberReference mr)
            {
                if (mr.Parent is ITypeDefOrRef parentTd)
                    mr.Parent = RewriteTypeDefOrRef(parentTd);
                if (mr.Signature is MethodSignature ms)
                    mr.Signature = RewriteMethodSignature(ms);
            }

            return mref;
        }

        void RewriteCustomAttributes(IHasCustomAttribute owner)
        {
            foreach (var ca in owner.CustomAttributes)
            {
                if (ca.Constructor is IMethodDefOrRef ctor && RewriteMethodDefOrRef(ctor) is ICustomAttributeType rewritten)
                    ca.Constructor = rewritten;
            }
        }

        RewriteCustomAttributes(module);

        foreach (var type in module.GetAllTypes())
        {
            if (typeMap.ContainsKey(type))
                continue;

            if (type.BaseType is not null)
                type.BaseType = RewriteTypeDefOrRef(type.BaseType);

            foreach (var iface in type.Interfaces)
            {
                if (iface.Interface is not null)
                    iface.Interface = RewriteTypeDefOrRef(iface.Interface);
            }

            foreach (var gp in type.GenericParameters)
            {
                RewriteCustomAttributes(gp);
                foreach (var constraint in gp.Constraints)
                {
                    if (constraint.Constraint is not null)
                        constraint.Constraint = RewriteTypeDefOrRef(constraint.Constraint);
                }
            }

            RewriteCustomAttributes(type);

            foreach (var field in type.Fields)
            {
                if (field.Signature is not null)
                    field.Signature.FieldType = RewriteSignature(field.Signature.FieldType);
                RewriteCustomAttributes(field);
            }

            foreach (var prop in type.Properties)
            {
                if (prop.Signature is not null)
                {
                    prop.Signature.ReturnType = RewriteSignature(prop.Signature.ReturnType);
                    for (var i = 0; i < prop.Signature.ParameterTypes.Count; i++)
                        prop.Signature.ParameterTypes[i] = RewriteSignature(prop.Signature.ParameterTypes[i]);
                }

                RewriteCustomAttributes(prop);
            }

            foreach (var ev in type.Events)
            {
                if (ev.EventType is not null)
                    ev.EventType = RewriteTypeDefOrRef(ev.EventType);
                RewriteCustomAttributes(ev);
            }

            foreach (var method in type.Methods)
            {
                method.CilMethodBody = null;
                if (method.Signature is not null)
                {
                    method.Signature.ReturnType = RewriteSignature(method.Signature.ReturnType);
                    for (var i = 0; i < method.Signature.ParameterTypes.Count; i++)
                        method.Signature.ParameterTypes[i] = RewriteSignature(method.Signature.ParameterTypes[i]);
                }

                foreach (var gp in method.GenericParameters)
                {
                    RewriteCustomAttributes(gp);
                    foreach (var constraint in gp.Constraints)
                    {
                        if (constraint.Constraint is not null)
                            constraint.Constraint = RewriteTypeDefOrRef(constraint.Constraint);
                    }
                }

                foreach (var paramDef in method.ParameterDefinitions)
                    RewriteCustomAttributes(paramDef);

                RewriteCustomAttributes(method);
            }

            for (var i = 0; i < type.MethodImplementations.Count; i++)
            {
                var impl = type.MethodImplementations[i];
                if (impl.Declaration is null)
                    continue;
                var rewrittenDecl = RewriteMethodDefOrRef(impl.Declaration);
                if (!ReferenceEquals(rewrittenDecl, impl.Declaration))
                    type.MethodImplementations[i] = new MethodImplementation(rewrittenDecl, impl.Body);
            }
        }

        for (var i = module.ExportedTypes.Count - 1; i >= 0; i--)
        {
            if (string.Equals(module.ExportedTypes[i].FullName, fullType, StringComparison.Ordinal))
                module.ExportedTypes.RemoveAt(i);
        }

        module.TopLevelTypes.Remove(target);
        module.Assembly?.Modules.Remove(module);
    }

    private static void BuildTypeReferenceMap(
        ModuleDefinition module,
        TypeDefinition type,
        IResolutionScope scope,
        Dictionary<ITypeDefOrRef, ITypeDefOrRef> map)
    {
        var typeRef = new TypeReference(module, scope, type.DeclaringType is null ? type.Namespace : null, type.Name);
        map[type] = typeRef;
        foreach (var nested in type.NestedTypes)
            BuildTypeReferenceMap(module, nested, typeRef, map);
    }
}
