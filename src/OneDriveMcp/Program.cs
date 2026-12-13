using System.Reflection;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using OneDriveMcp;
using OneDriveMcp.Accounts;
using OneDriveMcp.Attachments;
using OneDriveMcp.Security;
using OneDriveMcp.Tools;

if (args.Length > 0 && SignInCommand.Verbs.Contains(args[0], StringComparer.OrdinalIgnoreCase))
    return await SignInCommand.RunAsync(args);

var builder = WebApplication.CreateBuilder(args);

// A 25 MiB base64Content is about 34 MB of JSON. /attachments raises its own limit per request.
builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = 64L * 1024 * 1024);

builder.Services.AddOneDriveAccounts(builder.Configuration);
builder.Services.AddOneDriveGraph(builder.Configuration);

builder.Services.AddOptions<McpOptions>()
    .Bind(builder.Configuration.GetSection(McpOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<McpOptions>, McpOptionsValidator>();

builder.Services.AddAuthentication(ApiKeyHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, ApiKeyHandler>(ApiKeyHandler.SchemeName, _ => { });
builder.Services.AddAuthorizationBuilder()
    .AddPolicy(ApiKeyHandler.PolicyName, policy => policy
        .AddAuthenticationSchemes(ApiKeyHandler.SchemeName)
        .RequireAuthenticatedUser());

var version = typeof(Program).Assembly
    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

builder.Services.AddMcpServer(options =>
    {
        options.ServerInfo = new() { Name = "onedrive-mcp", Version = version.Split('+')[0] };
        options.ServerInstructions =
            "Microsoft OneDrive for one or more accounts. Every path is a OneDrive path, starting " +
            "with '/' at the drive root; nothing refers to a local disk. Call list_accounts to see " +
            "the account names the other tools take.";
    })
    .WithHttpTransport()
    .WithTools<AccountTools>()
    .WithTools<DriveTools>()
    .WithTools<FileTools>()
    .WithTools<WriteTools>()
    .WithTools<SharingTools>();

builder.Services.AddHealthChecks();

var app = builder.Build();

app.UseAuthentication();
app.UseAuthorization();

app.MapHealthChecks("/healthz");

var mcp = app.MapMcp("/mcp");
var attachments = app.MapAttachmentEndpoints();
if (app.Services.GetRequiredService<IOptions<McpOptions>>().Value.RequireApiKey)
{
    // A client that can call tools can stage files for them, and nobody else can.
    mcp.RequireAuthorization(ApiKeyHandler.PolicyName);
    attachments.RequireAuthorization(ApiKeyHandler.PolicyName);
}

await app.RunAsync();
return 0;

/// <summary>Entry point; public so integration tests can host it.</summary>
public partial class Program;
