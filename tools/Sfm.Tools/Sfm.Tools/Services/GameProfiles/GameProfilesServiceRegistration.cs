using Microsoft.Extensions.DependencyInjection;
using Sfm.Tools.Services.GameProfiles.Handlers;

namespace Sfm.Tools.Services.GameProfiles;

public static class GameProfilesServiceRegistration
{
    public static IServiceCollection AddGameProfilesServices(this IServiceCollection services) =>
        services
            .AddSingleton<ProfileLoader>()
            .AddSingleton<IEntryHandler, BepInExConfigHandler>()
            .AddSingleton<IEntryHandler, FileEntryHandler>()
            .AddSingleton<ProfileFiles>()
            .AddSingleton<GameProcess>();
}
