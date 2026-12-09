using BepInEx;
using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP;

namespace Sfm.Mods.TemplateMod;

[BepInPlugin(PluginInfo.Guid, PluginInfo.Name, PluginInfo.Version)]
public sealed class Plugin : BasePlugin
{
    private ConfigEntry<bool> _enabled = null!;

    public override void Load()
    {
        _enabled = Config.Bind("General", "Enabled", true, "Enable this mod.");
        Log.LogInfo($"{PluginInfo.Name} {PluginInfo.Version} loaded; enabled={_enabled.Value}");
    }
}
