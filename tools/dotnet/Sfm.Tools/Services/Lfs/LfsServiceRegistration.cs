using Microsoft.Extensions.DependencyInjection;

namespace Sfm.Tools.Services.Lfs;

public static class LfsServiceRegistration
{
    public static IServiceCollection AddLfsServices(this IServiceCollection services) =>
        services
            .AddSingleton<LfsArchiveService>();
}
