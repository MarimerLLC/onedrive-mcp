using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol.Client;
using OneDriveMcp.Accounts;
using OneDriveMcp.Graph;

namespace OneDriveMcp.Tests;

/// <summary>Hosts the server in memory with two accounts, a fake token source and one API key.</summary>
internal sealed class TestServerFactory : WebApplicationFactory<Program>
{
    public const string ApiKey = "test-key-0123456789abcdef0123456789abcdef";

    public FakeTokenSource Tokens { get; } = new();

    public FakeGraphHandler Graph { get; } = new();

    public Dictionary<string, string?> Settings { get; } = new()
    {
        ["OneDrive:ClientId"] = "00000000-0000-0000-0000-000000000001",
        ["OneDrive:DataPath"] = Path.Combine(Path.GetTempPath(), "onedrive-mcp-tests"),
        ["OneDrive:Accounts:personal:Tenant"] = "consumers",
        ["OneDrive:Accounts:marimer:Tenant"] = "organizations",
        ["Mcp:ApiKeys:0"] = ApiKey,
        // Each host wipes its staging directory at startup, so parallel hosts need their own.
        ["Attachments:Directory"] = Path.Combine(Path.GetTempPath(), "onedrive-mcp-tests", Guid.NewGuid().ToString("N")),
    };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        foreach (var (key, value) in Settings)
            builder.UseSetting(key, value);

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<ITokenSource>();
            services.AddSingleton<ITokenSource>(Tokens);
            services.AddHttpClient<GraphClient>().ConfigurePrimaryHttpMessageHandler(() => Graph);
            services.AddHttpClient(GraphClient.ContentClientName).ConfigurePrimaryHttpMessageHandler(() => Graph);
            services.Configure<GraphRetryOptions>(o =>
            {
                o.Delay = (_, _) => Task.CompletedTask;
                o.OperationWait = TimeSpan.FromMilliseconds(200);
            });
            services.AddHttpClient(GraphClient.MonitorClientName).ConfigurePrimaryHttpMessageHandler(() => Graph);
        });
    }

    public async Task<McpClient> CreateMcpClientAsync(string? apiKey = ApiKey)
    {
        var http = CreateClient();
        var headers = new Dictionary<string, string>();
        if (apiKey is not null)
            headers["Authorization"] = $"Bearer {apiKey}";

        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(http.BaseAddress!, "/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = headers,
            },
            http,
            ownsHttpClient: true);

        return await McpClient.CreateAsync(transport);
    }
}

internal sealed class FakeTokenSource : ITokenSource
{
    public Dictionary<string, SignInState> States { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task<SignInState> GetStateAsync(string account, CancellationToken cancellationToken) =>
        Task.FromResult(States.TryGetValue(account, out var state) ? state : new SignInState(false, null));

    public Task<string> GetAccessTokenAsync(string account, CancellationToken cancellationToken) =>
        States.TryGetValue(account, out var state) && state.SignedIn
            ? Task.FromResult($"token-for-{account}")
            : throw new NotSignedInException(account);
}
