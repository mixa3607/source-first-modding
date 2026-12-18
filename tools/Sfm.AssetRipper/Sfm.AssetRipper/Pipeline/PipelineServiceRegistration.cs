using Microsoft.Extensions.DependencyInjection;
using Sfm.AssetRipper.Pipeline.Modifiers;

namespace Sfm.AssetRipper.Pipeline;

internal static class PipelineServiceRegistration
{
    public static IServiceCollection AddRipperPipelineModifiers(this IServiceCollection services) =>
        services
            .AddSingleton<IRipperPipelineModifier, AudioQualityModifier>()
            .AddSingleton<IRipperPipelineModifier, RgbmLightmapModifier>()
            .AddSingleton<IRipperPipelineModifier, SpritePackageModifier>();
}
