using Microsoft.Extensions.Options;
using ModelContextProtocol;

namespace OneDriveMcp.Accounts;

/// <summary>Turns a tool's <c>account</c> argument into a configured account name.</summary>
public sealed class AccountResolver(IOptions<OneDriveOptions> options)
{
    private readonly OneDriveOptions _options = options.Value;

    public IReadOnlyCollection<string> Names => _options.Accounts.Keys;

    /// <summary>
    /// The configured name for <paramref name="account"/>. It may be left out only when exactly one
    /// account is configured.
    /// </summary>
    /// <exception cref="McpException">Unknown account, or one is required and missing.</exception>
    public string Resolve(string? account)
    {
        if (string.IsNullOrWhiteSpace(account))
        {
            if (_options.Accounts.Count == 1)
                return _options.Accounts.Keys.Single();
            throw new McpException(
                $"'account' is required because several accounts are configured: {string.Join(", ", Names)}.");
        }

        var match = _options.Accounts.Keys.FirstOrDefault(
            k => string.Equals(k, account.Trim(), StringComparison.OrdinalIgnoreCase));
        return match ?? throw new McpException(
            $"Unknown account '{account}'. Configured accounts: {string.Join(", ", Names)}.");
    }

    /// <summary>work, personal or any, from the account's authority tenant.</summary>
    public string KindOf(string account) =>
        _options.Accounts[account].Tenant.ToLowerInvariant() switch
        {
            "consumers" or SignInState.MsaTenantId => "personal",
            "common" => "any",
            _ => "work",
        };
}
