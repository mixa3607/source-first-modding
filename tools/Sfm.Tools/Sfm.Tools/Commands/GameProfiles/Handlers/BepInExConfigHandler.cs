using Microsoft.Extensions.Logging;
using Sfm.Tools.Commands.GameProfiles.Profile;
using Sfm.Tools.Commands.GameProfiles.Profile.Manifest;

namespace Sfm.Tools.Commands.GameProfiles.Handlers;

internal sealed class BepInExConfigHandler(ILogger<BepInExConfigHandler> logger) : IEntryHandler
{
    private readonly ILogger<BepInExConfigHandler> _logger = logger;

    public bool IsApplicable(string virtualPath) =>
        virtualPath.StartsWith("BepInEx/config/", StringComparison.OrdinalIgnoreCase) &&
        virtualPath.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase);

    public bool SupportsOperation(OperationMode mode) => mode == OperationMode.BepInExConfigSet;

    public bool RequiresLayerRoot(OperationMode mode) => false;

    public void ValidateOperation(string layerName, Operation operation)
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

    public DesiredEntry MergeDesired(DesiredEntry? existing,
        string virtualPath, string targetFsPath,
        Layer layer, Operation operation, string? sourceFsPath)
    {
        if (operation.Mode != OperationMode.BepInExConfigSet)
        {
            throw new IOException(
                $"Operation {operation.Mode} in layer '{layer.Name}' cannot target BepInEx .cfg file: /{virtualPath}");
        }

        if (!IsCanonicalConfigFile(virtualPath))
        {
            throw new IOException(
                $"bepinexConfigSet path in layer '{layer.Name}' must be a .cfg file under /BepInEx/config/: /{virtualPath}");
        }

        var desired = existing is not null
            ? ((Desired)existing) with { Layer = layer, Operation = operation, }
            : new Desired(this, virtualPath, targetFsPath, layer, operation,
                new Dictionary<BepInExConfigKey, string>(), []);

        foreach (var (section, entries) in operation.BepInExConfigSet!)
        {
            foreach (var (key, value) in entries)
            {
                var configKey = new BepInExConfigKey(section, key);
                if (desired.SettingsMap.ContainsKey(configKey))
                {
                    var index = desired.OrderedSettings.FindIndex(pair => pair.Key == configKey);
                    desired.OrderedSettings[index] = new KeyValuePair<BepInExConfigKey, string>(configKey, value);
                }
                else
                {
                    desired.OrderedSettings.Add(new KeyValuePair<BepInExConfigKey, string>(configKey, value));
                }

                desired.SettingsMap[configKey] = value;
            }
        }

        return desired;
    }

    public IReadOnlyDictionary<string, ActualEntry> ReadActual(
        IReadOnlyDictionary<string, string> files,
        IReadOnlySet<string> desiredPaths)
    {
        var result = new Dictionary<string, ActualEntry>(files.Count, StringComparer.Ordinal);
        foreach (var (virtualPath, fsPath) in files)
        {
            var doc = desiredPaths.Contains(virtualPath)
                ? BepInExConfigDocument.Parse(File.ReadAllText(fsPath, BepInExConfigDocument.Encoding))
                : null;
            result[virtualPath] = new Actual(this, virtualPath, fsPath, doc);
        }

        return result;
    }

    public IReadOnlyList<PlannedChange> BuildPlan(
        IReadOnlyDictionary<string, ActualEntry> actual,
        IReadOnlyDictionary<string, DesiredEntry> desired)
    {
        var changes = new List<PlannedChange>();
        foreach (var entry in desired.Values.Cast<Desired>())
        {
            if (!actual.TryGetValue(entry.VirtualPath, out var found))
            {
                var content = BepInExConfigDocument.Empty().Apply(entry.OrderedSettings);
                changes.Add(new PlanItem(this, entry.TargetFsPath, entry.Layer, entry.Operation, content));
                continue;
            }

            var actualConfig = (Actual)found;
            var doc = actualConfig.Document!;
            if (!doc.HasChanges(entry.SettingsMap))
            {
                continue;
            }

            changes.Add(new PlanItem(
                this,
                entry.TargetFsPath,
                entry.Layer,
                entry.Operation,
                doc.Apply(entry.OrderedSettings)));
        }

        return changes;
    }

    public void Apply(PlannedChange change)
    {
        var item = (PlanItem)change;
        _logger.LogDebug("Write BepInEx config {Path}", item.TargetFsPath);
        Directory.CreateDirectory(Path.GetDirectoryName(item.TargetFsPath)!);
        File.Delete(item.TargetFsPath);
        File.WriteAllText(item.TargetFsPath, item.Content, BepInExConfigDocument.Encoding);
    }

    private static bool IsCanonicalConfigFile(string virtualPath) =>
        virtualPath.StartsWith("BepInEx/config/", StringComparison.Ordinal) &&
        virtualPath.EndsWith(".cfg", StringComparison.Ordinal) &&
        Path.GetFileName(virtualPath).Length > ".cfg".Length;

    private sealed record Desired(
        IEntryHandler Handler,
        string VirtualPath,
        string TargetFsPath,
        Layer Layer,
        Operation Operation,
        Dictionary<BepInExConfigKey, string> SettingsMap,
        List<KeyValuePair<BepInExConfigKey, string>> OrderedSettings)
        : DesiredEntry(Handler, VirtualPath, TargetFsPath, Layer, Operation);

    private sealed record Actual(
        IEntryHandler Handler,
        string VirtualPath,
        string FsPath,
        BepInExConfigDocument? Document)
        : ActualEntry(Handler, VirtualPath, FsPath);

    private sealed record PlanItem(
        IEntryHandler Handler,
        string TargetFsPath,
        Layer Layer,
        Operation Operation,
        string Content)
        : PlannedChange(Handler, TargetFsPath, Layer, Operation);
}
