using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace OneDriveMcp.Accounts;

/// <summary>The <c>OneDrive</c> configuration section.</summary>
public sealed class OneDriveOptions
{
    public const string SectionName = "OneDrive";

    /// <summary>Application (client) ID of the Entra app registration. Public client, no secret.</summary>
    public string? ClientId { get; set; }

    /// <summary>
    /// Directory for this server's own state (token caches under <c>tokens/</c>). Never shared with
    /// another pod. Defaults to a per-user folder for local runs; the container sets <c>/data</c>.
    /// </summary>
    public string? DataPath { get; set; }

    /// <summary>Configured accounts, keyed by the name tools take in their <c>account</c> argument.</summary>
    public Dictionary<string, AccountOptions> Accounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string ResolveDataPath() =>
        string.IsNullOrWhiteSpace(DataPath)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "onedrive-mcp")
            : DataPath;
}

public sealed class AccountOptions
{
    /// <summary>
    /// Entra authority tenant: <c>consumers</c> for a personal Microsoft account,
    /// <c>organizations</c> for any work or school account, or a tenant ID or domain.
    /// </summary>
    public string Tenant { get; set; } = "";

    /// <summary>
    /// Optional UPN. When the token cache holds more than one identity, this picks the one to use.
    /// </summary>
    public string? LoginHint { get; set; }
}

internal sealed partial class OneDriveOptionsValidator : IValidateOptions<OneDriveOptions>
{
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$")]
    private static partial Regex AccountNamePattern();

    public ValidateOptionsResult Validate(string? name, OneDriveOptions options)
    {
        var failures = new List<string>();

        if (options.Accounts.Count == 0)
            failures.Add("OneDrive:Accounts must configure at least one account.");

        if (!Guid.TryParse(options.ClientId, out _))
            failures.Add("OneDrive:ClientId must be the app registration's application (client) ID.");

        foreach (var (accountName, account) in options.Accounts)
        {
            if (!AccountNamePattern().IsMatch(accountName))
                failures.Add($"Account name '{accountName}' must be lowercase letters, digits and dashes (max 32).");
            if (string.IsNullOrWhiteSpace(account.Tenant))
                failures.Add($"OneDrive:Accounts:{accountName}:Tenant is required (consumers, organizations, or a tenant ID).");
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
