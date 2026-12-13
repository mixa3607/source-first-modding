using BepInEx;
using BepInEx.Configuration;
#if SFM_MONO
using BepInEx.Unity.Mono;
#else
using BepInEx.Unity.IL2CPP;
#endif

namespace Sfm.Mods.TemplateMod;

/// <summary>
///     Starter BepInEx plugin template supporting both Mono and IL2CPP backends.
/// </summary>
[BepInPlugin(PluginInfo.Guid, PluginInfo.Name, PluginInfo.Version)]
#if SFM_MONO
public sealed class Plugin : BaseUnityPlugin
{
    private ConfigEntry<bool> _enabled = null!;

    private void Awake()
    {
        _enabled = Config.Bind("General", "Enabled", true, "Enable this mod.");
        Logger.LogInfo($"{PluginInfo.Name} {PluginInfo.Version} loaded; enabled={_enabled.Value}");
    }
}
#else
public sealed class Plugin : BasePlugin
{
    private ConfigEntry<bool> _enabled = null!;

    /// <inheritdoc />
    public override void Load()
    {
        _enabled = Config.Bind("General", "Enabled", true, "Enable this mod.");
        Log.LogInfo($"{PluginInfo.Name} {PluginInfo.Version} loaded; enabled={_enabled.Value}");
    }
}
#endif
