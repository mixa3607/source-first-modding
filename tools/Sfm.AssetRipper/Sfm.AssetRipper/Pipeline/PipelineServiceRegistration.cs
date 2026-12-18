using Microsoft.Extensions.DependencyInjection;
using Sfm.AssetRipper.Pipeline.Modifiers;
using Sfm.AssetRipper.Pipeline.Modifiers.Shaders;

namespace Sfm.AssetRipper.Pipeline;

internal static class PipelineServiceRegistration
{
    public static IServiceCollection AddRipperPipelineModifiers(this IServiceCollection services) =>
        services
            .AddSingleton<IRipperPipelineModifier, AudioQualityModifier>()
            .AddSingleton<IRipperPipelineModifier, RgbmLightmapModifier>()
            .AddSingleton<IRipperPipelineModifier, SpritePackageModifier>()
            .AddSingleton<IRipperPipelineModifier, ShaderRipperModifier>();
}
