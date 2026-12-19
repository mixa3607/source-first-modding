using AsmResolver.DotNet;
using AsmResolver.DotNet.Signatures;
using AsmResolver.PE.DotNet.Metadata.Tables;

namespace Sfm.Tools.Services.Roslyn;

internal static class DummyDllMetadataPatcher
{
    // Bump whenever any DummyDll metadata repair changes behavior.
    public const string PatcherVersion = "v9";

    public static bool PatchReference(ModuleDefinition module)
    {
        var modified = HideDuplicateInjectedHelpers(module);
        modified |= RestoreMissingDefaultMembers(module);
        modified |= NormalizeBclAssemblyReferences(module);
        modified |= RestoreStrippedAttributePropertyGetters(module);
        modified |= RestoreStrippedUnityTypes(module);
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

            if (type.HasCustomAttribute("System.Reflection.DefaultMemberAttribute"))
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

    private static bool RestoreStrippedUnityTypes(ModuleDefinition module)
    {
        if (!string.Equals(module.Assembly?.Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase))
            return false;

        if (module.FindTopLevelType("UnityEngine", "Projector") is not null)
            return false;

        var baseType = module.FindTopLevelType("UnityEngine", "Behaviour")
                       ?? module.FindTopLevelType("UnityEngine", "Object");
        var projector = new TypeDefinition(
            "UnityEngine",
            "Projector",
            TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            baseType);
        module.TopLevelTypes.Add(projector);
        return true;
    }

    private static ICustomAttributeType ResolveDefaultMemberCtor(ModuleDefinition module)
    {
        var defaultMemberType = module.FindTopLevelType("System.Reflection", "DefaultMemberAttribute");
        if (defaultMemberType is not null)
        {
            foreach (var m in defaultMemberType.Methods)
            {
                if (string.Equals(m.Name, ".ctor", StringComparison.Ordinal) && m.Parameters.Count == 1)
                    return m;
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
