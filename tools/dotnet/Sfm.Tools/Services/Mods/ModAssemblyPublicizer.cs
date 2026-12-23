using AsmResolver.DotNet;
using AsmResolver.PE.DotNet.Metadata.Tables;

namespace Sfm.Tools.Services.Mods;

internal readonly record struct PublicizeStats(int Types, int Fields, int Methods);

internal static class ModAssemblyPublicizer
{
    public static PublicizeStats PublicizeModule(ModuleDefinition module)
    {
        var typesChanged = 0;
        var fieldsChanged = 0;
        var methodsChanged = 0;

        foreach (var type in module.GetAllTypes())
        {
            if (type.IsModuleType || IsCompilerGenerated(type))
                continue;

            if (!HasCompilerGeneratedAncestor(type))
            {
                if (!type.IsNested)
                {
                    if ((type.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public)
                    {
                        type.Attributes = (type.Attributes & ~TypeAttributes.VisibilityMask) | TypeAttributes.Public;
                        typesChanged++;
                    }
                }
                else
                {
                    if ((type.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.NestedPublic)
                    {
                        type.Attributes = (type.Attributes & ~TypeAttributes.VisibilityMask) | TypeAttributes.NestedPublic;
                        typesChanged++;
                    }
                }
            }

            // Never publicize a field whose name collides with an event, property, method, or nested type
            // (e.g. C# `public event Action Foo;` generates a `private Action Foo;` backing field).
            var reservedMemberNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ev in type.Events)
            {
                if (ev.Name is { } n)
                    reservedMemberNames.Add(n.Value);
            }

            foreach (var prop in type.Properties)
            {
                if (prop.Name is { } n)
                    reservedMemberNames.Add(n.Value);
            }

            foreach (var m in type.Methods)
            {
                if (m.Name is { } n)
                    reservedMemberNames.Add(n.Value);
            }

            foreach (var nested in type.NestedTypes)
            {
                if (nested.Name is { } n)
                    reservedMemberNames.Add(n.Value);
            }

            var explicitImplMethods = new HashSet<MethodDefinition>();
            foreach (var impl in type.MethodImplementations)
            {
                if (impl.Body is MethodDefinition bodyDef)
                    explicitImplMethods.Add(bodyDef);
            }

            foreach (var field in type.Fields)
            {
                if (field.IsPublic)
                    continue;
                if (IsCompilerGeneratedName(field.Name?.Value) || HasCompilerGeneratedAttribute(field.CustomAttributes))
                    continue;
                if (field.Name is { } fname && reservedMemberNames.Contains(fname.Value))
                    continue;

                field.Attributes = (field.Attributes & ~FieldAttributes.FieldAccessMask) | FieldAttributes.Public;
                fieldsChanged++;
            }

            foreach (var method in type.Methods)
            {
                if (method.IsPublic)
                    continue;

                var mname = method.Name?.Value;
                if (mname is null || mname == ".cctor")
                    continue;
                if (mname == "Finalize" && method.Parameters.Count == 0)
                    continue;
                if (explicitImplMethods.Contains(method))
                    continue;
                if (mname != ".ctor" && (mname.Contains('.') || IsCompilerGeneratedName(mname)))
                    continue;
                if (HasCompilerGeneratedAttribute(method.CustomAttributes))
                    continue;

                // Preserve `override` methods (IsVirtual && !IsNewSlot) so subclasses overriding protected BCL
                // members (e.g. Stream.Dispose(bool)) do not trigger CS0507.
                if (method.IsVirtual && !method.IsNewSlot)
                    continue;

                method.Attributes = (method.Attributes & ~MethodAttributes.MemberAccessMask) | MethodAttributes.Public;
                methodsChanged++;
            }
        }

        return new PublicizeStats(typesChanged, fieldsChanged, methodsChanged);
    }

    private static bool HasCompilerGeneratedAncestor(TypeDefinition type)
    {
        var cur = type.DeclaringType;
        while (cur is not null)
        {
            if (IsCompilerGenerated(cur))
                return true;
            cur = cur.DeclaringType;
        }

        return false;
    }

    private static bool IsCompilerGenerated(TypeDefinition type) =>
        IsCompilerGeneratedName(type.Name?.Value) || HasCompilerGeneratedAttribute(type.CustomAttributes);

    private static bool IsCompilerGeneratedName(string? name) =>
        name is not null && (name.Contains('<') || name.Contains('>') || name.Contains('$'));

    private static bool HasCompilerGeneratedAttribute(IList<CustomAttribute> attrs) =>
        attrs.Any(a => a.Constructor?.DeclaringType?.FullName == "System.Runtime.CompilerServices.CompilerGeneratedAttribute");
}
