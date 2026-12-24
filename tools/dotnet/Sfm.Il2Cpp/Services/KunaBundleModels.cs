using System.Text.Json.Serialization;
using JetBrains.Annotations;

namespace Sfm.Il2Cpp.Services;

internal sealed record Il2CppExportOptions(
    string GameAssemblyPath,
    string MetadataPath,
    string OutDir,
    string? UnityVersion,
    bool EmitSqlite = true);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed record Il2CppExportSummary(
    string OutDir,
    string UnityVersion,
    float MetadataVersion,
    string ImageBaseHex,
    ClassLayoutInfo ClassLayout,
    int Assemblies,
    int Types,
    int GenericTypes,
    int Fields,
    int Methods,
    int ScriptMethods,
    int FunctionRanges,
    int Strings,
    int Metadata,
    int MetadataMethods,
    int Enums,
    int FieldEnumTypes,
    int RgctxTables,
    long TypesHBytes,
    long KunaMetadataJsonBytes,
    string? SqlitePath);

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed class KunaMetadataBundle
{
    [JsonPropertyName("schema_version")] public int SchemaVersion { get; set; }
    [JsonPropertyName("metadata_version")] public float MetadataVersion { get; set; }
    [JsonPropertyName("unity_version")] public string UnityVersion { get; set; } = string.Empty;
    [JsonPropertyName("pointer_size")] public int PointerSize { get; set; }
    [JsonPropertyName("image_base")] public ulong ImageBase { get; set; }
    [JsonPropertyName("class_layout")] public ClassLayoutInfo ClassLayout { get; set; } = new();
    [JsonPropertyName("methods")] public List<KunaMethodEntry> Methods { get; set; } = [];
    [JsonPropertyName("addresses")] public List<ulong> Addresses { get; set; } = [];
    [JsonPropertyName("strings")] public List<KunaStringEntry> Strings { get; set; } = [];
    [JsonPropertyName("metadata")] public List<KunaMetadataEntry> Metadata { get; set; } = [];
    [JsonPropertyName("metadata_methods")] public List<KunaMetadataMethodEntry> MetadataMethods { get; set; } = [];
    [JsonPropertyName("enums")] public Dictionary<string, Dictionary<string, string>> Enums { get; set; } = new(StringComparer.Ordinal);
    [JsonPropertyName("field_enum_types")] public Dictionary<string, string> FieldEnumTypes { get; set; } = new(StringComparer.Ordinal);
    [JsonPropertyName("qualified_field_enum_types")] public Dictionary<string, string> QualifiedFieldEnumTypes { get; set; } = new(StringComparer.Ordinal);
    [JsonPropertyName("rgctx")] public Dictionary<string, List<RgctxEntry>> Rgctx { get; set; } = new(StringComparer.Ordinal);
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed class ClassLayoutInfo
{
    [JsonPropertyName("static_fields_offset")] public int StaticFieldsOffset { get; set; }
    [JsonPropertyName("rgctx_data_offset")] public int RgctxDataOffset { get; set; }
    [JsonPropertyName("cctor_finished_offset")] public int CctorFinishedOffset { get; set; }
    [JsonPropertyName("vtable_offset")] public int VtableOffset { get; set; }
    [JsonPropertyName("method_rgctx_offset")] public int MethodRgctxOffset { get; set; }
    [JsonPropertyName("header_variant")] public string HeaderVariant { get; set; } = "v29";
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed class KunaMethodEntry
{
    [JsonPropertyName("rva")] public ulong Rva { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("c_name")] public string CName { get; set; } = string.Empty;
    [JsonPropertyName("signature")] public string Signature { get; set; } = string.Empty;
    [JsonPropertyName("declaring_type")] public string? DeclaringType { get; set; }
    [JsonPropertyName("is_static")] public bool IsStatic { get; set; }
    [JsonPropertyName("is_generic_instance")] public bool IsGenericInstance { get; set; }
    [JsonPropertyName("rgctx_method_key")] public string? RgctxMethodKey { get; set; }
    [JsonPropertyName("rgctx_type_key")] public string? RgctxTypeKey { get; set; }
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed class KunaStringEntry
{
    [JsonPropertyName("rva")] public ulong Rva { get; set; }
    [JsonPropertyName("value")] public string Value { get; set; } = string.Empty;
    [JsonPropertyName("id")] public uint Id { get; set; }
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed class KunaMetadataEntry
{
    [JsonPropertyName("rva")] public ulong Rva { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("kind")] public string Kind { get; set; } = string.Empty;
    [JsonPropertyName("c_type")] public string CType { get; set; } = string.Empty;
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed class KunaMetadataMethodEntry
{
    [JsonPropertyName("rva")] public ulong Rva { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("method_rva")] public ulong MethodRva { get; set; }
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal sealed class RgctxEntry
{
    [JsonPropertyName("index")] public int Index { get; set; }
    [JsonPropertyName("kind")] public string Kind { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("c_type")] public string? CType { get; set; }
    [JsonPropertyName("method_rva")] public ulong? MethodRva { get; set; }
}
