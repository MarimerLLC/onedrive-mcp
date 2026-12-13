using Microsoft.Extensions.Options;
using OneDriveMcp.Accounts;

namespace OneDriveMcp;

internal static class ServiceCollectionExtensions
{
    /// <summary>Account configuration, validation and MSAL token caches. Shared by the server and the CLI.</summary>
    public static IServiceCollection AddOneDriveAccounts(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<OneDriveOptions>()
            .Bind(configuration.GetSection(OneDriveOptions.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<OneDriveOptions>, OneDriveOptionsValidator>();

        services.AddSingleton<MsalTokenSource>();
        services.AddSingleton<ITokenSource>(sp => sp.GetRequiredService<MsalTokenSource>());
        services.AddSingleton<AccountResolver>();
        return services;
    }
}
