using Microsoft.Extensions.DependencyInjection;

namespace Sfm.Tools.Services.Mods;

public static class ModsServiceRegistration
{
    public static IServiceCollection AddModsServices(this IServiceCollection services) =>
        services
            .AddSingleton<ModRefsService>();
}
