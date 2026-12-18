using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using JetBrains.Annotations;

namespace Sfm.Tools.Services.Polish;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class PolishPlan
{
    [JsonPropertyName("renames")]
    [AllowNull]
    public List<RenameEntry> Renames { get; set => field = value ?? []; } = [];

    [JsonPropertyName("comments")]
    [AllowNull]
    public List<CommentEntry> Comments { get; set => field = value ?? []; } = [];
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class RenameEntry
{
    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("method")]
    public string? Method { get; set; }

    [JsonPropertyName("parameterTypes")]
    public List<string>? ParameterTypes { get; set; }

    [JsonPropertyName("kind")]
    public string? Kind { get; set; }

    [JsonPropertyName("old")]
    public string Old { get; set; } = "";

    [JsonPropertyName("new")]
    public string New { get; set; } = "";

    [JsonPropertyName("line")]
    public int? Line { get; set; }
}

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
public sealed class CommentEntry
{
    [JsonPropertyName("target")]
    public string Target { get; set; } = "";

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("method")]
    public string? Method { get; set; }

    [JsonPropertyName("parameterTypes")]
    public List<string>? ParameterTypes { get; set; }

    [JsonPropertyName("summary")]
    public string Summary { get; set; } = "";
}
