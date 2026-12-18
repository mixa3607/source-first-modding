using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Sfm.Common.Services.Config;

namespace Sfm.Tools.Commands.Config;

internal sealed class CommandHandlers(
    IRepoConfigService configService,
    ILogger<CommandHandlers> logger)
{
    private readonly IRepoConfigService _configService = configService;
    private readonly ILogger<CommandHandlers> _logger = logger;

    public int Root(string? fromPath)
    {
        try
        {
            var root = _configService.FindRepoRoot(fromPath);
            Console.Out.WriteLine(root);
            return 0;
        }
        catch (ConfigUsageException ex)
        {
            _logger.LogError("{Message}", ex.Message);
            return 2;
        }
        catch (Exception ex)
        {
            _logger.LogError("Config root failed: {Message}", ex.Message);
            return 2;
        }
    }

    public int Get(
        string selectorText,
        string? tool,
        string? defaultsPath,
        bool noLocal,
        ConfigOutputFormat format,
        string? defaultValue,
        bool explain,
        string? repoRoot)
    {
        try
        {
            var selector = ConfigSelector.Parse(selectorText);
            var config = _configService.Load(repoRoot, new ConfigLoadOptions(tool, defaultsPath, IncludeLocal: !noLocal));

            if (explain)
            {
                var explanation = config.Explain(selector);
                WriteExplanation(explanation, format);
                return explanation.Found && explanation.Value is not null ? 0 : 1;
            }

            var found = config.TrySelect(selector, out var value);
            if (!found || value is null)
            {
                if (defaultValue is not null)
                {
                    WriteValue(JsonValue.Create(defaultValue), selectorText, format);
                    return 0;
                }

                var reason = !found ? "not found" : "null";
                _logger.LogError("Configuration key '{Selector}' is {Reason}.", selectorText, reason);
                return 1;
            }

            WriteValue(value, selectorText, format);
            return 0;
        }
        catch (ConfigQueryException ex)
        {
            _logger.LogError("{Message}", ex.Message);
            return 1;
        }
        catch (ConfigUsageException ex)
        {
            _logger.LogError("{Message}", ex.Message);
            return 2;
        }
        catch (Exception ex)
        {
            _logger.LogError("Config get failed: {Message}", ex.Message);
            return 2;
        }
    }

    public int Dump(
        string? tool,
        string? defaultsPath,
        bool noLocal,
        ConfigOutputFormat format,
        bool explain,
        string? repoRoot)
    {
        try
        {
            if (format == ConfigOutputFormat.Raw)
            {
                throw new ConfigUsageException("'config dump' does not support '--format raw'. Use 'yaml' or 'json'.");
            }

            var config = _configService.Load(repoRoot, new ConfigLoadOptions(tool, defaultsPath, IncludeLocal: !noLocal));
            JsonNode payload = explain
                ? BuildDumpExplainNode(config)
                : config.Root;

            var rendered = format == ConfigOutputFormat.Json
                ? YamlJsonConverter.ToJsonString(payload)
                : YamlJsonConverter.ToYamlString(payload);
            Console.Out.WriteLine(rendered);
            return 0;
        }
        catch (ConfigUsageException ex)
        {
            _logger.LogError("{Message}", ex.Message);
            return 2;
        }
        catch (Exception ex)
        {
            _logger.LogError("Config dump failed: {Message}", ex.Message);
            return 2;
        }
    }

    private static void WriteValue(JsonNode? value, string selectorText, ConfigOutputFormat format)
    {
        switch (format)
        {
            case ConfigOutputFormat.Raw:
                YamlJsonConverter.TryFormatRaw(value, selectorText, out var lines);
                foreach (var line in lines)
                {
                    Console.Out.WriteLine(line);
                }

                break;

            case ConfigOutputFormat.Json:
                Console.Out.WriteLine(YamlJsonConverter.ToJsonString(value));
                break;

            case ConfigOutputFormat.Yaml:
                Console.Out.WriteLine(YamlJsonConverter.ToYamlString(value));
                break;

            default:
                throw new ConfigUsageException($"Unsupported output format '{format}'.");
        }
    }

    private static void WriteExplanation(ConfigExplanation explanation, ConfigOutputFormat format)
    {
        if (format == ConfigOutputFormat.Raw)
        {
            Console.Out.Write(FormatHumanExplanation(explanation));
            return;
        }

        var node = BuildExplainNode(explanation);
        var rendered = format == ConfigOutputFormat.Json
            ? YamlJsonConverter.ToJsonString(node)
            : YamlJsonConverter.ToYamlString(node);
        Console.Out.WriteLine(rendered);
    }

    private static string FormatHumanExplanation(ConfigExplanation explanation)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"selector: {explanation.Selector}");
        sb.AppendLine($"found: {(explanation.Found ? "true" : "false")}");
        sb.AppendLine($"source: {explanation.EffectiveLayer ?? "(none)"}");
        sb.AppendLine($"value: {(explanation.Found ? FormatCompactNode(explanation.Value) : "(missing)")}");
        sb.AppendLine("layers:");
        for (var i = 0; i < explanation.Layers.Count; i++)
        {
            var layer = explanation.Layers[i];
            var detail = layer.Status switch
            {
                ConfigLayerStatus.Missing => "(not found)",
                ConfigLayerStatus.SkippedNoLocal => "(skipped: --no-local)",
                ConfigLayerStatus.Loaded when !layer.HasValue => "(absent)",
                ConfigLayerStatus.Loaded => FormatCompactNode(layer.Value),
                _ => layer.Status.ToString(),
            };
            var marker = layer.HasValue && string.Equals(layer.Layer, explanation.EffectiveLayer, StringComparison.Ordinal)
                ? "  <-- effective"
                : string.Empty;
            sb.AppendLine($"  [{i + 1}] {layer.Layer}: {detail}{marker}");
        }

        return sb.ToString();
    }

    private static string FormatCompactNode(JsonNode? node)
    {
        return node is null ? "null" : node.ToJsonString();
    }

    private static JsonObject BuildExplainNode(ConfigExplanation explanation)
    {
        var layersArray = new JsonArray();
        foreach (var layer in explanation.Layers)
        {
            var layerObj = new JsonObject
            {
                ["layer"] = layer.Layer,
                ["status"] = FormatStatus(layer.Status),
                ["hasValue"] = layer.HasValue,
            };
            if (layer.HasValue)
            {
                layerObj["value"] = layer.Value?.DeepClone();
            }

            layersArray.Add(layerObj);
        }

        return new JsonObject
        {
            ["selector"] = explanation.Selector,
            ["found"] = explanation.Found,
            ["source"] = explanation.EffectiveLayer,
            ["value"] = explanation.Found ? explanation.Value?.DeepClone() : null,
            ["layers"] = layersArray,
        };
    }

    private static JsonObject BuildDumpExplainNode(ResolvedConfig config)
    {
        var layersArray = new JsonArray();
        foreach (var layer in config.Layers)
        {
            layersArray.Add(new JsonObject
            {
                ["layer"] = layer.Label,
                ["path"] = layer.FullPath,
                ["status"] = FormatStatus(layer.Status),
            });
        }

        return new JsonObject
        {
            ["repoRoot"] = config.RepoRoot,
            ["layers"] = layersArray,
            ["config"] = config.Root.DeepClone(),
        };
    }

    private static string FormatStatus(ConfigLayerStatus status)
    {
        return status switch
        {
            ConfigLayerStatus.Loaded => "loaded",
            ConfigLayerStatus.Missing => "missing",
            ConfigLayerStatus.SkippedNoLocal => "skipped-no-local",
            _ => status.ToString(),
        };
    }
}
