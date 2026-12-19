using System.Text.Json.Nodes;

namespace Sfm.Mods.RuntimeMcp;

internal static class McpToolCatalog
{
    public static JsonArray BuildToolsList() =>
    [
        Tool(
            "get_status",
            "Get live Unity runtime status",
            "Returns game metadata, scripting backend, active scene, frame rate, timeScale, screen resolution, buffered log counts, and keys stored in RuntimeStash.",
            Schema(),
            readOnly: true),
        Tool(
            "get_logs",
            "Read buffered BepInEx and Unity logs",
            "Reads recent BepInEx, Harmony, plugin, and Unity engine log messages (including exceptions and stack traces). Pass since_id from a previous call's nextId to fetch only newly emitted logs.",
            Schema(
                ("limit", IntProp("Maximum number of most recent matching entries to return (1..1000, default 50).")),
                ("level", EnumProp("Minimum or exact severity filter (default 'all').", "all", "error", "warning", "info", "debug")),
                ("filter", StringProp("Case-insensitive substring match against message or log source.")),
                ("since_id", IntProp("Return only log entries with id >= since_id.")),
                ("clear", BoolProp("Clear buffered logs after reading (default false)."))),
            readOnly: true),
        Tool(
            "list_scenes",
            "List loaded and build scenes",
            "Lists all currently loaded Unity scenes plus DontDestroyOnLoad, and optionally unloaded scenes from Build Settings.",
            Schema(
                ("include_unloaded", BoolProp("Include unloaded scenes declared in Unity Build Settings (default false)."))),
            readOnly: true),
        Tool(
            "search_objects",
            "Search Unity objects in memory",
            "Searches live Unity objects (GameObject, Component, ScriptableObject, or any UnityEngine.Object subtype) by name, hierarchy path, type, and scene, returning Unity instanceId values for inspect_object.",
            Schema(
                ("query", StringProp("Case-insensitive object name substring (or exact name when exact=true).")),
                ("path", StringProp("Case-insensitive transform hierarchy path substring (e.g. 'Canvas/MainMenu').")),
                ("type", StringProp("Full or short UnityEngine.Object type name (default 'UnityEngine.GameObject').")),
                ("scene", StringProp("Filter by scene name (e.g. 'DontDestroyOnLoad').")),
                ("include_inactive", BoolProp("Include inactive GameObjects and components (default true).")),
                ("exact", BoolProp("Match object name exactly instead of by substring (default false).")),
                ("limit", IntProp("Maximum number of matches to return (1..500, default 50)."))),
            readOnly: true),
        Tool(
            "inspect_object",
            "Inspect a Unity object or stashed value",
            "Dumps transform, components, child hierarchy, and field/property values of a Unity object (by instance_id or hierarchy_path) or any object stored in RuntimeStash (by stash_key).",
            Schema(
                ("instance_id", IntProp("Unity Object.GetInstanceID() returned by search_objects or inspect_object.")),
                ("hierarchy_path", StringProp("Transform hierarchy path of a GameObject (e.g. 'Main Camera' or 'Canvas/Panel').")),
                ("stash_key", StringProp("Key of an object previously saved via RuntimeStash.Set(key, value).")),
                ("component", StringProp("When target is a GameObject, inspect the component matching this type name or 0-based index.")),
                ("include_non_public", BoolProp("Include private and internal fields and properties (default false).")),
                ("max_children", IntProp("Maximum immediate child transforms to list (1..500, default 50).")),
                ("max_members", IntProp("Maximum fields/properties to serialize (1..500, default 100)."))),
            readOnly: true),
        Tool(
            "capture_screenshot",
            "Capture an in-game PNG screenshot",
            "Captures the rendered game frame to a PNG file and optionally returns the image inline so visual UI, shader, mesh, and gameplay state can be inspected directly.",
            Schema(
                ("output_path", StringProp("Optional output PNG path (absolute Windows path, or relative to BepInEx/screenshots/).")),
                ("super_size", IntProp("Resolution multiplier (1..4, default 1).")),
                ("return_image", BoolProp("Include inline PNG image content in the MCP response (default true)."))),
            readOnly: true),
        Tool(
            "execute_csharp",
            "Compile and execute C# on Unity's main thread",
            "Compiles C# code on the host via Roslyn against all game, Unity, Harmony, and BepInEx assemblies and executes it on Unity's main thread. Accepts top-level statements, trailing expressions, helper/Harmony patch classes, or a full class with `public static object? Run()`. Use `RuntimeStash.Set(key, obj)` / `RuntimeStash.Get<T>(key)` to persist state across calls and `RuntimeStash.Log(msg)` to emit diagnostic output.",
            Schema(
                ("code", StringProp("Inline C# statements, expression, or full script source.")),
                ("file", StringProp("Path to a .cs script file on the host (absolute, or relative to repository root)."))),
            readOnly: false),
    ];

    private static JsonObject Tool(
        string name,
        string title,
        string description,
        JsonObject inputSchema,
        bool readOnly) =>
        new()
        {
            ["name"] = name,
            ["title"] = title,
            ["description"] = description,
            ["inputSchema"] = inputSchema,
            ["annotations"] = new JsonObject
            {
                ["title"] = title,
                ["readOnlyHint"] = readOnly,
                ["destructiveHint"] = !readOnly,
                ["idempotentHint"] = readOnly,
                ["openWorldHint"] = false,
            },
        };

    private static JsonObject Schema(params (string Name, JsonObject Prop)[] properties)
    {
        var props = new JsonObject();
        foreach (var (name, prop) in properties)
            props[name] = prop;

        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = props,
        };
    }

    private static JsonObject StringProp(string description) =>
        new() { ["type"] = "string", ["description"] = description };

    private static JsonObject IntProp(string description) =>
        new() { ["type"] = "integer", ["description"] = description };

    private static JsonObject BoolProp(string description) =>
        new() { ["type"] = "boolean", ["description"] = description };

    private static JsonObject EnumProp(string description, params string[] values)
    {
        var arr = new JsonArray();
        foreach (var value in values)
            arr.Add(value);

        return new JsonObject
        {
            ["type"] = "string",
            ["enum"] = arr,
            ["description"] = description,
        };
    }
}
