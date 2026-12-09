using Microsoft.Extensions.Logging;
using Sfm.Tools.Commands.GameProfiles.Handlers;
using Sfm.Tools.Commands.GameProfiles.Profile.Manifest;
using Sfm.Tools.Services;
using Sfm.Tools.Services.Serialization;

namespace Sfm.Tools.Commands.GameProfiles.Profile;

internal sealed class ProfileLoader
{
    private readonly ICommandFileManager _files;
    private readonly ISerializationService _serializer;
    private readonly ILogger<ProfileLoader> _logger;

    public ProfileLoader(
        ICommandFileManager files,
        ISerializationService serializer,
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
        var manifest = _serializer.Deserialize<ProfileManifest>(yaml, SerializationFormat.Auto);

        var layers = new List<Layer>(manifest.Layers.Count);
        foreach (var entry in manifest.Layers)
        {
            layers.Add(ResolveLayer(repoRootPath, entry));
        }

        return new Profile
        {
            Layers = layers,
        };
    }

    private Layer ResolveLayer(string repoRootPath, ProfileLayerManifest entry)
    {
        if (entry.From is not null)
        {
            return LoadExternalLayer(repoRootPath, entry);
        }

        if (string.IsNullOrWhiteSpace(entry.Name))
        {
            throw new ArgumentException("Inline layer must specify 'name'.");
        }

        if (entry.Operations is null)
        {
            throw new ArgumentException($"Layer '{entry.Name}' must specify 'operations'.");
        }

        var layer = new Layer
        {
            Name = entry.Name,
            Root = entry.Root,
            Operations = entry.Operations,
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
        ProfilePaths.CheckDirectories(Path.GetDirectoryName(layerFilePath)!);
        if (File.Exists(layerFilePath) && File.GetAttributes(layerFilePath).HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException($"Linked layer manifest is not supported: {layerFilePath}");
        }

        var yaml = _files.ReadString(layerFilePath);
        var external = _serializer.Deserialize<LayerManifest>(yaml, SerializationFormat.Auto);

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
                case OperationMode.Hardlink:
                    requiresRoot = true;
                    if (op.BepInExConfigSet is not null)
                    {
                        throw new ArgumentException(
                            $"Layer '{layer.Name}' operation {op.Mode} cannot specify 'bepinexConfigSet'.");
                    }

                    break;

                case OperationMode.BepInExConfigSet:
                    ValidateBepInExConfigSetOperation(layer.Name, op);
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

    private static void ValidateBepInExConfigSetOperation(string layerName, Operation op)
    {
        if (op.BepInExConfigSet is null || op.BepInExConfigSet.Count == 0)
        {
            throw new ArgumentException(
                $"Layer '{layerName}' operation {op.Mode} on '{op.Path}' must specify non-empty 'bepinexConfigSet'.");
        }

        foreach (var (section, entries) in op.BepInExConfigSet)
        {
            if (entries is null || entries.Count == 0)
            {
                throw new ArgumentException(
                    $"Layer '{layerName}' config section '{section}' on '{op.Path}' cannot be empty.");
            }

            foreach (var (key, value) in entries)
            {
                BepInExConfigDocument.ValidateDefinition(section, key);
                BepInExConfigDocument.ValidateValue(section, key, value);
            }
        }
    }
}
