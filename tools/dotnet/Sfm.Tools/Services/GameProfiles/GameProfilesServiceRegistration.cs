using Microsoft.Extensions.DependencyInjection;

namespace Sfm.Tools.Services.GameProfiles;

public static class GameProfilesServiceRegistration
{
    public static IServiceCollection AddGameProfilesServices(this IServiceCollection services) =>
        services
            .AddSingleton<ProfileLoader>()
            .AddSingleton<ProfileFiles>()
            .AddSingleton<GameProcess>()
            .AddSingleton<RuntimeEvalCompiler>()
            .AddSingleton<RuntimeControlClient>();
}
