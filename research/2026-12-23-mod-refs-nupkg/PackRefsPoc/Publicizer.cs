#nullable enable

using AsmResolver.DotNet;
using AsmResolver.PE.DotNet.Metadata.Tables;

namespace PackRefsPoc;

internal readonly record struct PublicizeStats(int Types, int Fields, int Methods);

internal static class Publicizer
{
    public static PublicizeStats PublicizeModule(ModuleDefinition module)
    {
        int typesChanged = 0;
        int fieldsChanged = 0;
        int methodsChanged = 0;

        foreach (TypeDefinition type in module.GetAllTypes())
        {
            if (type.IsModuleType || IsCompilerGenerated(type))
                continue;

            // Publicize type unless an ancestor is compiler-generated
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

            // Collect event/property/method/nested-type names so we never publicize a field that collides
            // (classic C# case: `public event Action Foo;` + `private Action Foo;` backing field).
            var reservedMemberNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (EventDefinition ev in type.Events)
            {
                if (ev.Name is { } n)
                    reservedMemberNames.Add(n.Value);
            }
            foreach (PropertyDefinition prop in type.Properties)
            {
                if (prop.Name is { } n)
                    reservedMemberNames.Add(n.Value);
            }
            foreach (MethodDefinition m in type.Methods)
            {
                if (m.Name is { } n)
                    reservedMemberNames.Add(n.Value);
            }
            foreach (TypeDefinition nested in type.NestedTypes)
            {
                if (nested.Name is { } n)
                    reservedMemberNames.Add(n.Value);
            }

            var explicitImplMethods = new HashSet<MethodDefinition>();
            foreach (MethodImplementation impl in type.MethodImplementations)
            {
                if (impl.Body is MethodDefinition bodyDef)
                    explicitImplMethods.Add(bodyDef);
            }

            foreach (FieldDefinition field in type.Fields)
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

            foreach (MethodDefinition method in type.Methods)
            {
                if (method.IsPublic)
                    continue;
                string? mname = method.Name?.Value;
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

                // Keep `override` methods (IsVirtual && !IsNewSlot) untouched when they might override
                // a protected BCL method (e.g. Stream.Dispose(bool)), avoiding CS0507 on subclassing.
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
        TypeDefinition? cur = type.DeclaringType;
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
