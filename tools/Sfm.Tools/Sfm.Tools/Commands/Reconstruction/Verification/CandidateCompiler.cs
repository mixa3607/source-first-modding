using System.Security.Cryptography;
using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Metadata.Tables;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Logging;

namespace Sfm.Tools.Commands.Reconstruction.Verification;

internal static class CandidateCompiler
{
    private const string CandidateAssemblyName = "ReconstructCandidate";

    public static (CSharpCompilation Compilation, SyntaxTree Tree, List<string> CompileErrors) Compile(
        string repoRoot, string sourceText, string fullType, ILogger logger, string assembly = "Assembly-CSharp")
    {
        var metadataName = TypeNameHelper.ToMetadataName(fullType);
        var refDir = Path.Combine(repoRoot, "extracted", "cpp2il", "output");
        var cacheDir = Path.Combine(repoRoot, "tools", "Sfm.Tools", ".cache", "reconstruction", "references");
        var references = BuildReferences(refDir, cacheDir, metadataName, assembly, logger);
        var syntaxTree = CSharpSyntaxTree.ParseText(sourceText, new CSharpParseOptions(LanguageVersion.CSharp14));
        var compilation = CSharpCompilation.Create(
            CandidateAssemblyName,
            [syntaxTree,],
            references,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                allowUnsafe: false,
                metadataImportOptions: MetadataImportOptions.Internal));

        var errors = new List<string>();
        var shortMetadataName = metadataName.Contains('.')
            ? metadataName[(metadataName.LastIndexOf('.') + 1)..]
            : metadataName;
        var shadowedTypeName = $"__Shadowed_{shortMetadataName}";
        var shadowedSimpleName = shadowedTypeName.Contains('`')
            ? shadowedTypeName[..shadowedTypeName.IndexOf('`')]
            : shadowedTypeName;
        var shadowedPrefix = $"__TargetShadowed.{shadowedSimpleName}";
        SemanticModel? semanticModel = null;

        foreach (var diag in compilation.GetDiagnostics())
        {
            if (diag.Severity != DiagnosticSeverity.Error)
                continue;

            var msg = diag.GetMessage();
            if (diag.Id is "CS0266" or "CS0029" or "CS1503" or "CS0019" or "CS1593" or "CS1662" or "CS0411")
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
                string.Equals(current.ContainingNamespace?.ToDisplayString(), "__TargetShadowed", StringComparison.Ordinal))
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
            throw new FileNotFoundException($"Missing recovered {targetImage}. See extracted/cpp2il/README.md.");

        cacheDir = Path.Combine(cacheDir, $"v5-{typeof(ModuleDefinition).Assembly.GetName().Version}");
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
                    RestoreMissingDefaultMembers(module);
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
            var modified = HideDuplicateInjectedHelpers(otherModule);
            modified |= RestoreMissingDefaultMembers(otherModule);
            modified |= RestoreMissingExtensionAttributes(otherModule);
            modified |= RestoreStrippedUnityTypes(otherModule);
            modified |= RestoreStrippedBclTypes(otherModule);
            modified |= RestoreStrippedAttributePropertyGetters(otherModule);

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

    private static bool HideDuplicateInjectedHelpers(ModuleDefinition module)
    {
        var changed = false;
        foreach (var t in module.TopLevelTypes)
        {
            if (!string.Equals(t.Namespace, "Cpp2ILInjected", StringComparison.Ordinal))
                continue;

            t.Namespace = "__Cpp2ILInjected_Hidden";
            t.Attributes = (t.Attributes & ~TypeAttributes.VisibilityMask) | TypeAttributes.NotPublic;
            changed = true;
        }

        return changed;
    }

    internal static bool RestoreMissingDefaultMembers(ModuleDefinition module)
    {
        ICustomAttributeType? defaultMemberCtor = null;
        var modified = false;

        foreach (var type in module.GetAllTypes())
        {
            if (type.Properties.Count == 0)
                continue;

            PropertyDefinition? indexerProp = null;
            foreach (var prop in type.Properties)
            {
                if (prop.Signature is { ParameterTypes.Count: > 0, })
                {
                    indexerProp = prop;
                    if (string.Equals(prop.Name, "Item", StringComparison.Ordinal))
                        break;
                }
            }

            if (indexerProp?.Name is null)
                continue;

            var hasDefaultMember = type.CustomAttributes
                .Any(ca => string.Equals(ca.Constructor?.DeclaringType?.FullName,
                    "System.Reflection.DefaultMemberAttribute", StringComparison.Ordinal));
            if (hasDefaultMember)
                continue;

            defaultMemberCtor ??= ResolveDefaultMemberCtor(module);
            var sig = new CustomAttributeSignature(
                new CustomAttributeArgument(module.CorLibTypeFactory.String, indexerProp.Name.Value));
            type.CustomAttributes.Add(new CustomAttribute(defaultMemberCtor, sig));
            modified = true;
        }

        return modified;
    }

    private static ICustomAttributeType ResolveDefaultMemberCtor(ModuleDefinition module)
    {
        foreach (var t in module.TopLevelTypes)
        {
            if (string.Equals(t.Namespace, "System.Reflection", StringComparison.Ordinal)
                && string.Equals(t.Name, "DefaultMemberAttribute", StringComparison.Ordinal))
            {
                foreach (var m in t.Methods)
                {
                    if (string.Equals(m.Name, ".ctor", StringComparison.Ordinal) && m.Parameters.Count == 1)
                        return m;
                }
            }
        }

        var factory = module.CorLibTypeFactory;
        var attrRef = factory.CorLibScope.CreateTypeReference("System.Reflection", "DefaultMemberAttribute");
        return attrRef.CreateMemberReference(".ctor", MethodSignature.CreateInstance(factory.Void, [factory.String,]));
    }

    private static bool RestoreMissingExtensionAttributes(ModuleDefinition module)
    {
        var enumerableType = module.TopLevelTypes.FirstOrDefault(t =>
            string.Equals(t.Namespace, "System.Linq", StringComparison.Ordinal) &&
            string.Equals(t.Name, "Enumerable", StringComparison.Ordinal));
        if (enumerableType is null)
            return false;

        var modified = false;
        ICustomAttributeType? extCtor = null;
        ICustomAttributeType GetExtensionCtor()
        {
            if (extCtor is not null)
                return extCtor;
            var factory = module.CorLibTypeFactory;
            var attrRef = factory.CorLibScope.CreateTypeReference(
                "System.Runtime.CompilerServices", "ExtensionAttribute");
            extCtor = attrRef.CreateMemberReference(".ctor", MethodSignature.CreateInstance(factory.Void));
            return extCtor;
        }

        static bool HasExtensionAttr(IHasCustomAttribute target) =>
            target.CustomAttributes.Any(ca =>
                string.Equals(ca.Constructor?.DeclaringType?.FullName,
                    "System.Runtime.CompilerServices.ExtensionAttribute", StringComparison.Ordinal));

        if (module.Assembly is not null && !HasExtensionAttr(module.Assembly))
        {
            module.Assembly.CustomAttributes.Add(new CustomAttribute(GetExtensionCtor(), new CustomAttributeSignature()));
            modified = true;
        }

        if (!HasExtensionAttr(enumerableType))
        {
            enumerableType.CustomAttributes.Add(new CustomAttribute(GetExtensionCtor(), new CustomAttributeSignature()));
            modified = true;
        }

        foreach (var method in enumerableType.Methods)
        {
            if (!method.IsPublic || !method.IsStatic || method.Parameters.Count == 0)
                continue;
            if (method.Name?.Value is "Empty" or "Range" or "Repeat" or ".cctor")
                continue;
            if (HasExtensionAttr(method))
                continue;

            method.CustomAttributes.Add(new CustomAttribute(GetExtensionCtor(), new CustomAttributeSignature()));
            modified = true;
        }

        return modified;
    }

    internal static bool RestoreStrippedAttributePropertyGetters(ModuleDefinition module)
    {
        var modified = false;

        foreach (var type in module.GetAllTypes())
        {
            if (type.Properties.Count == 0 || !InheritsFromAttribute(type))
                continue;

            foreach (var prop in type.Properties)
            {
                if (prop.GetMethod is not null || prop.SetMethod is not { IsPublic: true, IsStatic: false, })
                    continue;
                if (prop.Signature is not { ParameterTypes.Count: 0, ReturnType: { } returnType, })
                    continue;

                var getterName = $"get_{prop.Name}";
                if (type.Methods.Any(m => string.Equals(m.Name, getterName, StringComparison.Ordinal) && m.Parameters.Count == 0))
                    continue;

                var getterSig = MethodSignature.CreateInstance(returnType);
                var getter = new MethodDefinition(
                    getterName,
                    MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                    getterSig);
                type.Methods.Add(getter);
                prop.Semantics.Add(new MethodSemantics(getter, MethodSemanticsAttributes.Getter));
                modified = true;
            }
        }

        return modified;
    }

    internal static bool NormalizeBclAssemblyReferences(ModuleDefinition module)
    {
        var modified = false;
        byte[] ecmaToken = [0xb7, 0x7a, 0x5c, 0x56, 0x19, 0x34, 0xe0, 0x89];
        byte[] msToken = [0xb0, 0x3f, 0x5f, 0x7f, 0x11, 0xd5, 0x0a, 0x3a];
        byte[] netstandardToken = [0xcc, 0x7b, 0x13, 0xff, 0xcd, 0x2d, 0xdd, 0x51];

        foreach (var asmRef in module.AssemblyReferences)
        {
            var name = asmRef.Name?.Value;
            if (string.IsNullOrEmpty(name) || asmRef.PublicKeyOrToken is { Length: > 0 })
                continue;

            if (string.Equals(name, "mscorlib", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "System", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "System.Core", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "System.Xml", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "System.Numerics", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "System.Runtime.Serialization", StringComparison.OrdinalIgnoreCase))
            {
                asmRef.Version = new Version(4, 0, 0, 0);
                asmRef.PublicKeyOrToken = ecmaToken;
                modified = true;
            }
            else if (string.Equals(name, "netstandard", StringComparison.OrdinalIgnoreCase))
            {
                asmRef.Version = new Version(2, 1, 0, 0);
                asmRef.PublicKeyOrToken = netstandardToken;
                modified = true;
            }
            else if (name.StartsWith("System.", StringComparison.OrdinalIgnoreCase))
            {
                asmRef.Version = new Version(4, 0, 0, 0);
                asmRef.PublicKeyOrToken = msToken;
                modified = true;
            }
        }

        return modified;
    }

    private static bool InheritsFromAttribute(TypeDefinition type)
    {
        var baseName = type.BaseType?.FullName;
        return string.Equals(baseName, "System.Attribute", StringComparison.Ordinal) ||
               (type.Name?.Value.EndsWith("Attribute", StringComparison.Ordinal) ?? false);
    }

    private static bool RestoreStrippedUnityTypes(ModuleDefinition module)
    {
        if (!string.Equals(module.Assembly?.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase))
            return false;

        if (module.TopLevelTypes.Any(t =>
                string.Equals(t.Namespace, "UnityEngine", StringComparison.Ordinal) &&
                string.Equals(t.Name, "Projector", StringComparison.Ordinal)))
        {
            return false;
        }

        var baseType = module.TopLevelTypes.FirstOrDefault(t =>
                           string.Equals(t.Namespace, "UnityEngine", StringComparison.Ordinal) &&
                           string.Equals(t.Name, "Behaviour", StringComparison.Ordinal))
                       ?? module.TopLevelTypes.FirstOrDefault(t =>
                           string.Equals(t.Namespace, "UnityEngine", StringComparison.Ordinal) &&
                           string.Equals(t.Name, "Object", StringComparison.Ordinal));
        var projector = new TypeDefinition(
            "UnityEngine",
            "Projector",
            TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            baseType);
        module.TopLevelTypes.Add(projector);
        return true;
    }

    private static bool RestoreStrippedBclTypes(ModuleDefinition module)
    {
        if (!string.Equals(module.Assembly?.Name, "mscorlib", StringComparison.OrdinalIgnoreCase))
            return false;

        var actionType = module.TopLevelTypes.FirstOrDefault(t =>
            string.Equals(t.Namespace, "System", StringComparison.Ordinal) &&
            string.Equals(t.Name, "Action", StringComparison.Ordinal));
        if (actionType is null)
            return false;

        var notifyCompletion = module.TopLevelTypes.FirstOrDefault(t =>
            string.Equals(t.Namespace, "System.Runtime.CompilerServices", StringComparison.Ordinal) &&
            string.Equals(t.Name, "INotifyCompletion", StringComparison.Ordinal));

        var modified = false;
        if (notifyCompletion is null)
        {
            notifyCompletion = new TypeDefinition(
                "System.Runtime.CompilerServices",
                "INotifyCompletion",
                TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract);
            var onCompletedSig = MethodSignature.CreateInstance(
                module.CorLibTypeFactory.Void,
                [actionType.ToTypeSignature(),]);
            notifyCompletion.Methods.Add(new MethodDefinition(
                "OnCompleted",
                MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Abstract |
                MethodAttributes.HideBySig | MethodAttributes.NewSlot,
                onCompletedSig));
            module.TopLevelTypes.Add(notifyCompletion);
            modified = true;
        }

        var criticalNotify = module.TopLevelTypes.FirstOrDefault(t =>
            string.Equals(t.Namespace, "System.Runtime.CompilerServices", StringComparison.Ordinal) &&
            string.Equals(t.Name, "ICriticalNotifyCompletion", StringComparison.Ordinal));
        if (criticalNotify is not null &&
            !criticalNotify.Interfaces.Any(i =>
                string.Equals(i.Interface?.FullName, "System.Runtime.CompilerServices.INotifyCompletion",
                    StringComparison.Ordinal)))
        {
            criticalNotify.Interfaces.Add(new InterfaceImplementation(notifyCompletion));
            modified = true;
        }

        foreach (var awaiter in module.TopLevelTypes.Where(t =>
                     string.Equals(t.Namespace, "System.Runtime.CompilerServices", StringComparison.Ordinal) &&
                     (string.Equals(t.Name, "TaskAwaiter", StringComparison.Ordinal) ||
                      string.Equals(t.Name, "TaskAwaiter`1", StringComparison.Ordinal))))
        {
            if (awaiter.Methods.Any(m => string.Equals(m.Name, "OnCompleted", StringComparison.Ordinal)))
                continue;
            var onCompletedSig = MethodSignature.CreateInstance(
                module.CorLibTypeFactory.Void,
                [actionType.ToTypeSignature(),]);
            awaiter.Methods.Add(new MethodDefinition(
                "OnCompleted",
                MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final |
                MethodAttributes.HideBySig | MethodAttributes.NewSlot,
                onCompletedSig));
            modified = true;
        }

        return modified;
    }

    private static void ShadowTargetType(ModuleDefinition module, string fullType, string targetImage)
    {
        foreach (var t in module.TopLevelTypes)
        {
            if (!string.Equals(t.FullName, fullType, StringComparison.Ordinal))
                continue;

            t.Namespace = "__TargetShadowed";
            t.Name = $"__Shadowed_{t.Name}";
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
