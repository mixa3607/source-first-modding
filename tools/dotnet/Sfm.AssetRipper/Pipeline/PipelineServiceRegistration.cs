using Microsoft.Extensions.DependencyInjection;
using Sfm.AssetRipper.Pipeline.Modifiers;
using Sfm.AssetRipper.Pipeline.Modifiers.Guids;
using Sfm.AssetRipper.Pipeline.Modifiers.Shaders;

namespace Sfm.AssetRipper.Pipeline;

internal static class PipelineServiceRegistration
{
    public static IServiceCollection AddRipperPipelineModifiers(this IServiceCollection services) =>
        services
            .AddTransient<IRipperPipelineModifier, DeterministicGuidModifier>()
            .AddTransient<IRipperPipelineModifier, RgbmLightmapModifier>()
            .AddTransient<IRipperPipelineModifier, SpritePackageModifier>()
            .AddTransient<IRipperPipelineModifier, ShaderRipperModifier>();
}
