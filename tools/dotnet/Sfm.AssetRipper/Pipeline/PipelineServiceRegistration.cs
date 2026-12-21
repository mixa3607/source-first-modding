using Microsoft.Extensions.DependencyInjection;
using Sfm.AssetRipper.Pipeline.Modifiers;
using Sfm.AssetRipper.Pipeline.Modifiers.Guids;
using Sfm.AssetRipper.Pipeline.Modifiers.Shaders;

namespace Sfm.AssetRipper.Pipeline;

internal static class PipelineServiceRegistration
{
    public static IServiceCollection AddRipperPipelineModifiers(this IServiceCollection services) =>
        services
            // AssetDeduplicationModifier must register before DeterministicGuidModifier so duplicates
            // are redirected before GUID assignment and disk-collision ordering run.
            .AddTransient<IRipperPipelineModifier, AssetDeduplicationModifier>()
            .AddTransient<IRipperPipelineModifier, DeterministicGuidModifier>()
            .AddTransient<IRipperPipelineModifier, LegacyFontModifier>()
            .AddTransient<IRipperPipelineModifier, ReflectionProbeModifier>()
            .AddTransient<IRipperPipelineModifier, TmpDynamicFontModifier>()
            .AddTransient<IRipperPipelineModifier, RgbmLightmapModifier>()
            .AddTransient<IRipperPipelineModifier, GraphicsAndQualitySettingsModifier>()
            .AddTransient<IRipperPipelineModifier, SpritePackageModifier>()
            .AddTransient<IRipperPipelineModifier, UrpProjectSettingsModifier>()
            .AddTransient<IRipperPipelineModifier, ShaderRipperModifier>();
}
