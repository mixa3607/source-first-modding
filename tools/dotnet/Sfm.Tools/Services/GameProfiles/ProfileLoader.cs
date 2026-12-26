using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Sfm.Tools.Services.GameProfiles.Handlers;
using Sfm.Tools.Services.GameProfiles.Manifest;
using Sfm.Common.Services.Serialization;
using Sfm.Common.Services;

namespace Sfm.Tools.Services.GameProfiles;

internal sealed class ProfileLoader
{
    private readonly CommandFileManager _files;
    private readonly SerializationService _serializer;
    private readonly ILogger<ProfileLoader> _logger;

    public ProfileLoader(
        CommandFileManager files,
        SerializationService serializer,
        ILogger<ProfileLoader> logger)
    {
        _files = files;
        _serializer = serializer;
        _logger = logger;
    }

    public Profile Load(string repoRootPath, string profileDirPath)
    {
        _logger.LogInformation("Read profile");
        var manifestPath = Path.Combine(profileDirPath, "profile.yaml");
        var yaml = _files.ReadString(manifestPath);
        var manifest = _serializer.DeserializeYaml<ProfileManifest>(yaml);

        var exeArgs = ValidateExeArgs(manifest.ExeArgs);

        var layers = new List<Layer>(manifest.Layers.Count);
        foreach (var entry in manifest.Layers)
        {
            layers.Add(ResolveLayer(repoRootPath, entry));
        }

        return new Profile
        {
            ExeArgs = exeArgs,
            Layers = layers,
        };
    }

    private static List<string> ValidateExeArgs(List<JsonNode?>? rawArgs)
    {
        if (rawArgs is null || rawArgs.Count == 0)
            return [];

        var result = new List<string>(rawArgs.Count);
        for (var i = 0; i < rawArgs.Count; i++)
        {
            if (rawArgs[i] is not JsonValue value)
                throw new ArgumentException($"Profile 'exeArgs' entry [{i}] must be a scalar string, number, or boolean.");

            var element = value.GetValue<JsonElement>();
            var text = element.ValueKind switch
            {
                JsonValueKind.String => element.GetString()!,
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => element.GetRawText(),
                _ => throw new ArgumentException($"Profile 'exeArgs' entry [{i}] must be a scalar string, number, or boolean."),
            };

            WslInterop.ValidateWindowsArgument(text, "exeArgs");
            result.Add(text);
        }

        return result;
    }

    private Layer ResolveLayer(string repoRootPath, ProfileLayerManifest entry)
    {
        if (entry.From is not null)
        {
            return LoadExternalLayer(repoRootPath, entry);
        }

        var layer = new Layer
        {
            Name = entry.Name!,
            Root = entry.Root,
            Operations = entry.Operations!,
            Disabled = entry.Disabled,
        };
        ValidateLayer(layer);
        return layer;
    }

    private Layer LoadExternalLayer(string repoRootPath, ProfileLayerManifest entry)
    {
        if (string.IsNullOrWhiteSpace(entry.From))
        {
            throw new ArgumentException("Layer 'from' path cannot be empty.");
        }

        if (entry.Root is not null || entry.Operations is not null)
        {
            throw new ArgumentException($"Layer with 'from' cannot specify 'root' or 'operations': {entry.From}");
        }

        if (entry.Name is not null && string.IsNullOrWhiteSpace(entry.Name))
        {
            throw new ArgumentException($"Layer '{entry.From}' override 'name' cannot be empty.");
        }

        var layerFilePath = ProfilePaths.ResolvePath(repoRootPath, entry.From);
        var yaml = _files.ReadString(layerFilePath);
        var external = _serializer.DeserializeYaml<LayerManifest>(yaml);

        var layer = new Layer
        {
            Name = entry.Name ?? external.Name,
            Root = external.Root,
            Operations = external.Operations,
            Disabled = entry.Disabled,
        };
        ValidateLayer(layer);
        return layer;
    }

    private static void ValidateLayer(Layer layer)
    {
        if (string.IsNullOrWhiteSpace(layer.Name))
        {
            throw new ArgumentException("Layer must specify 'name'.");
        }

        if (layer.Operations is null)
        {
            throw new ArgumentException($"Layer '{layer.Name}' must specify 'operations'.");
        }

        var requiresRoot = false;
        foreach (var op in layer.Operations)
        {
            if (string.IsNullOrWhiteSpace(op.Path))
            {
                throw new ArgumentException($"Layer '{layer.Name}' operation must specify 'path'.");
            }

            switch (op.Mode)
            {
                case OperationMode.Copy:
                    requiresRoot = true;
                    if (op.BepInExConfigSet is not null)
                    {
                        throw new ArgumentException(
                            $"Layer '{layer.Name}' operation {op.Mode} cannot specify 'bepinexConfigSet'.");
                    }

                    break;

                case OperationMode.BepInExConfigSet:
                    ValidateBepInExConfigSet(layer.Name, op);
                    break;

                default:
                    throw new ArgumentException($"Unsupported operation mode in layer '{layer.Name}': {op.Mode}");
            }
        }

        if (requiresRoot && string.IsNullOrWhiteSpace(layer.Root))
        {
            throw new ArgumentException($"Layer '{layer.Name}' must specify 'root'.");
        }
    }

    private static void ValidateBepInExConfigSet(string layerName, Operation operation)
    {
        if (operation.BepInExConfigSet is null || operation.BepInExConfigSet.Count == 0)
        {
            throw new ArgumentException(
                $"Layer '{layerName}' operation {operation.Mode} on '{operation.Path}' must specify non-empty 'bepinexConfigSet'.");
        }

        foreach (var (section, entries) in operation.BepInExConfigSet)
        {
            if (entries is null || entries.Count == 0)
            {
                throw new ArgumentException(
                    $"Layer '{layerName}' config section '{section}' on '{operation.Path}' cannot be empty.");
            }

            foreach (var (key, value) in entries)
            {
                BepInExConfigDocument.ValidateDefinition(section, key);
                BepInExConfigDocument.ValidateValue(section, key, value);
            }
        }
    }
}
