using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace OneDriveMcp.Security;

/// <summary>The <c>Mcp</c> configuration section.</summary>
public sealed class McpOptions
{
    public const string SectionName = "Mcp";

    /// <summary>Require an API key on <c>/mcp</c> (and, later, <c>/attachments</c>). On by default.</summary>
    public bool RequireApiKey { get; set; } = true;

    /// <summary>Accepted keys. Several are allowed so a key can be rotated without downtime.</summary>
    public List<string> ApiKeys { get; set; } = [];
}

internal sealed class McpOptionsValidator : IValidateOptions<McpOptions>
{
    public ValidateOptionsResult Validate(string? name, McpOptions options)
    {
        if (!options.RequireApiKey)
            return ValidateOptionsResult.Success;

        if (options.ApiKeys.Count(k => !string.IsNullOrWhiteSpace(k)) == 0)
            return ValidateOptionsResult.Fail(
                "Mcp:ApiKeys must hold at least one key while Mcp:RequireApiKey is true.");

        return options.ApiKeys.Any(k => k.Length is > 0 and < 32)
            ? ValidateOptionsResult.Fail("Each Mcp:ApiKeys entry must be at least 32 characters.")
            : ValidateOptionsResult.Success;
    }
}

/// <summary>
/// Accepts <c>Authorization: Bearer &lt;key&gt;</c> or <c>X-Api-Key: &lt;key&gt;</c>, compared in
/// constant time.
/// </summary>
internal sealed class ApiKeyHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> schemeOptions,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder,
    IOptionsMonitor<McpOptions> mcpOptions)
    : AuthenticationHandler<AuthenticationSchemeOptions>(schemeOptions, loggerFactory, encoder)
{
    public const string SchemeName = "ApiKey";
    public const string PolicyName = "McpClient";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var presented = ReadPresentedKey();
        if (presented is null)
            return Task.FromResult(AuthenticateResult.NoResult());

        var presentedHash = SHA256.HashData(Encoding.UTF8.GetBytes(presented));
        var match = false;
        foreach (var key in mcpOptions.CurrentValue.ApiKeys)
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            var keyHash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
            match |= CryptographicOperations.FixedTimeEquals(presentedHash, keyHash);
        }

        if (!match)
            return Task.FromResult(AuthenticateResult.Fail("Invalid API key."));

        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "mcp-client")], SchemeName);
        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
    }

    private string? ReadPresentedKey()
    {
        var authorization = Request.Headers.Authorization.ToString();
        if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return authorization["Bearer ".Length..].Trim();

        var apiKey = Request.Headers["X-Api-Key"].ToString();
        return string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
    }
}
