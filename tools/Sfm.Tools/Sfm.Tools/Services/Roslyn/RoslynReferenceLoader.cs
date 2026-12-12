using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Metadata.Tables;
using Microsoft.CodeAnalysis;

namespace Sfm.Tools.Services.Roslyn;

internal static class RoslynReferenceLoader
{
    // Bump whenever any DummyDll metadata patcher below changes behavior.
    public const string PatcherVersion = "v6";

    public static MetadataReference LoadPatchedProjectReference(string dllPath)
    {
        var module = ModuleDefinition.FromFile(dllPath);
        var patched = RestoreMissingDefaultMembers(module);
        patched |= NormalizeBclAssemblyReferences(module);
        patched |= RestoreStrippedAttributePropertyGetters(module);
        patched |= RestoreMissingExtensionAttributes(module);
        patched |= RestoreStrippedUnityTypes(module);

        if (!patched)
            return MetadataReference.CreateFromFile(dllPath);

        using var ms = new MemoryStream();
        module.Write(ms);
        return MetadataReference.CreateFromImage(ms.ToArray());
    }

    public static bool PatchDummyDllForCandidate(ModuleDefinition module)
    {
        var modified = HideDuplicateInjectedHelpers(module);
        modified |= RestoreMissingDefaultMembers(module);
        modified |= RestoreMissingExtensionAttributes(module);
        modified |= RestoreStrippedUnityTypes(module);
        modified |= RestoreStrippedBclTypes(module);
        modified |= RestoreStrippedAttributePropertyGetters(module);
        return modified;
    }

    public static bool HideDuplicateInjectedHelpers(ModuleDefinition module)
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

    public static bool RestoreMissingDefaultMembers(ModuleDefinition module)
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

    public static bool RestoreMissingExtensionAttributes(ModuleDefinition module)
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

    public static bool RestoreStrippedAttributePropertyGetters(ModuleDefinition module)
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

    public static bool NormalizeBclAssemblyReferences(ModuleDefinition module)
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

    public static bool RestoreStrippedUnityTypes(ModuleDefinition module)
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

    public static bool RestoreStrippedBclTypes(ModuleDefinition module)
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

    public static IReadOnlyList<string> ResolveBclReferenceAssemblies()
    {
        var preferredTfm = $"net{Environment.Version.Major}.0";
        var runtimeAssemblyDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
        if (!string.IsNullOrEmpty(runtimeAssemblyDir))
        {
            var dotnetRoot = FindDotnetRoot(runtimeAssemblyDir);
            if (dotnetRoot is not null)
            {
                var refPackParent = Path.Combine(dotnetRoot, "packs", "Microsoft.NETCore.App.Ref");
                if (Directory.Exists(refPackParent))
                {
                    var packDirs = Directory.EnumerateDirectories(refPackParent)
                        .OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal)
                        .ToList();

                    var preferredDir = packDirs
                        .Select(d => Path.Combine(d, "ref", preferredTfm))
                        .FirstOrDefault(Directory.Exists);

                    var chosenRefDir = preferredDir ?? packDirs
                        .Select(d => Path.Combine(d, "ref"))
                        .Where(Directory.Exists)
                        .SelectMany(Directory.EnumerateDirectories)
                        .OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal)
                        .FirstOrDefault();

                    if (chosenRefDir is not null)
                        return Directory.EnumerateFiles(chosenRefDir, "*.dll").OrderBy(p => p, StringComparer.Ordinal).ToList();
                }
            }
        }

        var tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string;
        if (!string.IsNullOrEmpty(tpa))
        {
            var bclFromTpa = tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Where(File.Exists)
                .Where(p =>
                {
                    var name = Path.GetFileName(p);
                    return name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
                           name.Equals("mscorlib.dll", StringComparison.OrdinalIgnoreCase) ||
                           name.Equals("netstandard.dll", StringComparison.OrdinalIgnoreCase);
                })
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();
            if (bclFromTpa.Count > 0)
                return bclFromTpa;
        }

        throw new InvalidOperationException("Unable to locate .NET BCL reference assemblies.");
    }

    public static List<string> EnumerateCSharpFiles(string rootDir)
    {
        var files = new List<string>();
        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            var current = stack.Pop();
            foreach (var subDir in Directory.EnumerateDirectories(current))
            {
                var name = Path.GetFileName(subDir);
                if (string.Equals(name, "bin", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "obj", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith('.'))
                {
                    continue;
                }

                stack.Push(subDir);
            }

            foreach (var file in Directory.EnumerateFiles(current, "*.cs"))
                files.Add(Path.GetFullPath(file));
        }

        files.Sort(StringComparer.Ordinal);
        return files;
    }

    public static string FormatDotFullName(INamedTypeSymbol type)
    {
        var parts = new Stack<string>();
        for (var cur = type; cur is not null; cur = cur.ContainingType)
            parts.Push(cur.Name);
        var joined = string.Join('.', parts);
        var ns = type.ContainingNamespace is { IsGlobalNamespace: false, } cns ? cns.ToDisplayString() : "";
        return string.IsNullOrEmpty(ns) ? joined : $"{ns}.{joined}";
    }

    public static string FormatMetadataFullName(INamedTypeSymbol type)
    {
        if (type.ContainingType is not null)
            return $"{FormatMetadataFullName(type.ContainingType)}+{type.MetadataName}";
        var ns = type.ContainingNamespace is { IsGlobalNamespace: false, } cns ? cns.ToDisplayString() : "";
        return string.IsNullOrEmpty(ns) ? type.MetadataName : $"{ns}.{type.MetadataName}";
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

    private static bool InheritsFromAttribute(TypeDefinition type)
    {
        var baseName = type.BaseType?.FullName;
        return string.Equals(baseName, "System.Attribute", StringComparison.Ordinal) ||
               (type.Name?.Value.EndsWith("Attribute", StringComparison.Ordinal) ?? false);
    }

    private static string? FindDotnetRoot(string startDir)
    {
        var current = new DirectoryInfo(startDir);
        while (current is not null)
        {
            if (Directory.Exists(Path.Combine(current.FullName, "packs")))
                return current.FullName;
            current = current.Parent;
        }

        return null;
    }
}
