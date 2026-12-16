using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Metadata.Tables;

namespace Sfm.Tools.Services.Roslyn;

internal static class DummyDllMetadataPatcher
{
    // Bump whenever any DummyDll metadata repair or stripped-type shim changes behavior.
    public const string PatcherVersion = "v8";

    public static bool PatchProjectReference(ModuleDefinition module)
    {
        var modified = ApplyCoreMetadataRepairs(module, hideCpp2IlInjected: false, normalizeBclRefs: true);
        modified |= ApplyStrippedTypeShims(module, includeBclAwaiterShims: false);
        return modified;
    }

    public static bool PatchCandidateReference(ModuleDefinition module)
    {
        var modified = ApplyCoreMetadataRepairs(module, hideCpp2IlInjected: true, normalizeBclRefs: false);
        modified |= ApplyStrippedTypeShims(module, includeBclAwaiterShims: true);
        return modified;
    }

    // Generic Cpp2IL / Il2CppDumper metadata repairs independent of a specific game.
    private static bool ApplyCoreMetadataRepairs(
        ModuleDefinition module,
        bool hideCpp2IlInjected,
        bool normalizeBclRefs)
    {
        var modified = hideCpp2IlInjected && HideDuplicateInjectedHelpers(module);
        modified |= RestoreMissingDefaultMembers(module);
        if (normalizeBclRefs)
            modified |= NormalizeBclAssemblyReferences(module);
        modified |= RestoreStrippedAttributePropertyGetters(module);
        return modified;
    }

    // Isolated shims for Unity/BCL types or attributes commonly stripped by IL2CPP bytecode stripping.
    private static bool ApplyStrippedTypeShims(ModuleDefinition module, bool includeBclAwaiterShims)
    {
        var modified = RestoreMissingExtensionAttributes(module);
        modified |= RestoreStrippedUnityTypes(module);
        modified |= RestoreStrippedMethodImplAttribute(module);
        if (includeBclAwaiterShims)
            modified |= RestoreStrippedBclTypes(module);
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
        byte[] ecmaToken = [0xb7, 0x7a, 0x5c, 0x56, 0x19, 0x34, 0xe0, 0x89,];
        byte[] msToken = [0xb0, 0x3f, 0x5f, 0x7f, 0x11, 0xd5, 0x0a, 0x3a,];
        byte[] netstandardToken = [0xcc, 0x7b, 0x13, 0xff, 0xcd, 0x2d, 0xdd, 0x51,];

        foreach (var asmRef in module.AssemblyReferences)
        {
            var name = asmRef.Name?.Value;
            if (string.IsNullOrEmpty(name) || asmRef.PublicKeyOrToken is { Length: > 0, })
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

    private static bool RestoreStrippedMethodImplAttribute(ModuleDefinition module)
    {
        if (!string.Equals(module.Assembly?.Name, "mscorlib", StringComparison.OrdinalIgnoreCase))
            return false;

        const string ns = "System.Runtime.CompilerServices";
        var modified = false;
        var factory = module.CorLibTypeFactory;

        var optionsType = module.TopLevelTypes.FirstOrDefault(t =>
            string.Equals(t.Namespace, ns, StringComparison.Ordinal) &&
            string.Equals(t.Name, "MethodImplOptions", StringComparison.Ordinal));
        if (optionsType is null)
        {
            var enumBase = module.TopLevelTypes.FirstOrDefault(t =>
                string.Equals(t.Namespace, "System", StringComparison.Ordinal) &&
                string.Equals(t.Name, "Enum", StringComparison.Ordinal));
            if (enumBase is null)
                return false;

            optionsType = new TypeDefinition(
                ns,
                "MethodImplOptions",
                TypeAttributes.Public | TypeAttributes.Sealed,
                enumBase);
            optionsType.Fields.Add(new FieldDefinition(
                "value__",
                FieldAttributes.Public | FieldAttributes.SpecialName | FieldAttributes.RuntimeSpecialName,
                new FieldSignature(factory.Int32)));

            var optionsSig = new FieldSignature(optionsType.ToTypeSignature());
            (string Name, int Value)[] entries =
            [
                ("Unmanaged", 4),
                ("NoInlining", 8),
                ("ForwardRef", 16),
                ("Synchronized", 32),
                ("NoOptimization", 64),
                ("PreserveSig", 128),
                ("AggressiveInlining", 256),
                ("AggressiveOptimization", 512),
                ("InternalCall", 4096),
            ];
            foreach (var (name, value) in entries)
            {
                var field = new FieldDefinition(
                    name,
                    FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault,
                    optionsSig)
                {
                    Constant = Constant.FromValue(value),
                };
                optionsType.Fields.Add(field);
            }

            module.TopLevelTypes.Add(optionsType);
            modified = true;
        }

        var attrType = module.TopLevelTypes.FirstOrDefault(t =>
            string.Equals(t.Namespace, ns, StringComparison.Ordinal) &&
            string.Equals(t.Name, "MethodImplAttribute", StringComparison.Ordinal));
        if (attrType is null)
        {
            var attributeBase = module.TopLevelTypes.FirstOrDefault(t =>
                string.Equals(t.Namespace, "System", StringComparison.Ordinal) &&
                string.Equals(t.Name, "Attribute", StringComparison.Ordinal));
            if (attributeBase is null)
                return modified;

            attrType = new TypeDefinition(
                ns,
                "MethodImplAttribute",
                TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
                attributeBase);

            const MethodAttributes ctorAttrs =
                MethodAttributes.Public | MethodAttributes.HideBySig |
                MethodAttributes.SpecialName | MethodAttributes.RuntimeSpecialName;
            var optionsSig = optionsType.ToTypeSignature();
            attrType.Methods.Add(new MethodDefinition(".ctor", ctorAttrs, MethodSignature.CreateInstance(factory.Void)));
            attrType.Methods.Add(new MethodDefinition(".ctor", ctorAttrs, MethodSignature.CreateInstance(factory.Void, [optionsSig,])));
            attrType.Methods.Add(new MethodDefinition(".ctor", ctorAttrs, MethodSignature.CreateInstance(factory.Void, [factory.Int16,])));

            var getter = new MethodDefinition(
                "get_Value",
                MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                MethodSignature.CreateInstance(optionsSig));
            attrType.Methods.Add(getter);
            var prop = new PropertyDefinition(
                "Value",
                PropertyAttributes.None,
                PropertySignature.CreateInstance(optionsSig));
            prop.Semantics.Add(new MethodSemantics(getter, MethodSemanticsAttributes.Getter));
            attrType.Properties.Add(prop);

            module.TopLevelTypes.Add(attrType);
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

    private static bool InheritsFromAttribute(TypeDefinition type)
    {
        var baseName = type.BaseType?.FullName;
        return string.Equals(baseName, "System.Attribute", StringComparison.Ordinal) ||
               (type.Name?.Value.EndsWith("Attribute", StringComparison.Ordinal) ?? false);
    }
}
