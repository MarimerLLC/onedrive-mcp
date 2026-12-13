using Microsoft.Extensions.Options;
using OneDriveMcp.Accounts;
using OneDriveMcp.Attachments;
using OneDriveMcp.Graph;
using OneDriveMcp.Tools;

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

    /// <summary>The Graph client, the content client for download redirects, and download limits.</summary>
    public static IServiceCollection AddOneDriveGraph(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<GraphRetryOptions>();
        services.AddOptions<DownloadOptions>()
            .Bind(configuration.GetSection(DownloadOptions.SectionName))
            .Validate(o => o.InlineMaxBytes > 0 && o.TextMaxBytes > 0, "Download limits must be positive.")
            .ValidateOnStart();

        services.AddHttpClient<GraphClient>(client =>
            {
                client.BaseAddress = new Uri(GraphClient.BaseUrl);
                client.Timeout = TimeSpan.FromMinutes(5);
            })
            // Graph answers /content with a redirect to a pre-authenticated URL. Following it here
            // would send the bearer token to that host, so GraphClient follows it itself.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

        services.AddHttpClient(GraphClient.ContentClientName, client => client.Timeout = TimeSpan.FromMinutes(5));
        services.AddHttpClient(GraphClient.MonitorClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

        services.AddOptions<UploadOptions>()
            .Bind(configuration.GetSection(UploadOptions.SectionName))
            .Validate(o => o.InlineMaxBytes > 0 && o.SimpleUploadMaxBytes > 0, "Upload limits must be positive.")
            .Validate(o => o.ChunkBytes > 0 && o.ChunkBytes % (320 * 1024) == 0, "Upload:ChunkBytes must be a multiple of 327680 (320 KiB).")
            .ValidateOnStart();

        services.AddOptions<AttachmentOptions>()
            .Bind(configuration.GetSection(AttachmentOptions.SectionName))
            .Validate(o => o.MaxFileBytes > 0 && o.MaxTotalBytes >= o.MaxFileBytes, "Attachments:MaxTotalBytes must be at least MaxFileBytes.")
            .Validate(o => o.TimeToLive > TimeSpan.Zero, "Attachments:TimeToLive must be positive.")
            .ValidateOnStart();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<AttachmentStore>();
        services.AddHostedService<AttachmentEvictionService>();
        return services;
    }
}
