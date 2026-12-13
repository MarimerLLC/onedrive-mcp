using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensions.Msal;

namespace OneDriveMcp.Accounts;

/// <summary>
/// One MSAL public client per configured account, each with its own token cache file under
/// <c>{DataPath}/tokens/</c>. Tokens are only ever acquired silently here; the device code flow
/// runs from the <c>signin</c> command.
/// </summary>
public sealed class MsalTokenSource(IOptions<OneDriveOptions> options, ILogger<MsalTokenSource> logger) : ITokenSource
{
    /// <summary>Delegated Graph scopes. MSAL adds <c>offline_access</c> itself.</summary>
    public static readonly string[] Scopes = ["Files.ReadWrite", "User.Read"];

    private readonly OneDriveOptions _options = options.Value;
    private readonly ConcurrentDictionary<string, Lazy<Task<IPublicClientApplication>>> _clients =
        new(StringComparer.OrdinalIgnoreCase);

    public async Task<SignInState> GetStateAsync(string account, CancellationToken cancellationToken)
    {
        var app = await GetClientAsync(account);
        var cached = await FindCachedAccountAsync(app, account);
        if (cached is null)
            return new SignInState(false, null);

        try
        {
            await app.AcquireTokenSilent(Scopes, cached).ExecuteAsync(cancellationToken);
            return new SignInState(true, cached.Username, cached.HomeAccountId?.TenantId);
        }
        catch (MsalUiRequiredException)
        {
            return new SignInState(false, cached.Username, cached.HomeAccountId?.TenantId);
        }
    }

    public async Task<string> GetAccessTokenAsync(string account, CancellationToken cancellationToken)
    {
        var app = await GetClientAsync(account);
        var cached = await FindCachedAccountAsync(app, account) ?? throw new NotSignedInException(account);

        try
        {
            var result = await app.AcquireTokenSilent(Scopes, cached).ExecuteAsync(cancellationToken);
            return result.AccessToken;
        }
        catch (MsalUiRequiredException ex)
        {
            logger.LogWarning("Account {Account} needs to sign in again: {Reason}", account, ex.ErrorCode);
            throw new NotSignedInException(account, ex);
        }
    }

    /// <summary>
    /// Runs the device code flow for an account and stores the result in its token cache.
    /// </summary>
    /// <returns>The signed-in username.</returns>
    public async Task<string> SignInWithDeviceCodeAsync(
        string account,
        Func<DeviceCodeResult, Task> showCode,
        CancellationToken cancellationToken)
    {
        var app = await GetClientAsync(account);
        var result = await app.AcquireTokenWithDeviceCode(Scopes, showCode).ExecuteAsync(cancellationToken);
        return result.Account.Username;
    }

    /// <summary>Removes every cached identity for the account.</summary>
    public async Task SignOutAsync(string account)
    {
        var app = await GetClientAsync(account);
        foreach (var cached in await app.GetAccountsAsync())
            await app.RemoveAsync(cached);
    }

    private async Task<IAccount?> FindCachedAccountAsync(IPublicClientApplication app, string account)
    {
        var cached = (await app.GetAccountsAsync()).ToList();
        var hint = _options.Accounts[account].LoginHint;
        if (!string.IsNullOrWhiteSpace(hint))
            return cached.FirstOrDefault(a => string.Equals(a.Username, hint, StringComparison.OrdinalIgnoreCase));
        return cached.FirstOrDefault();
    }

    private Task<IPublicClientApplication> GetClientAsync(string account)
    {
        if (!_options.Accounts.ContainsKey(account))
            throw new ArgumentException($"Unknown account '{account}'.", nameof(account));

        return _clients.GetOrAdd(
            account,
            name => new Lazy<Task<IPublicClientApplication>>(() => CreateClientAsync(name))).Value;
    }

    private async Task<IPublicClientApplication> CreateClientAsync(string account)
    {
        var tenant = _options.Accounts[account].Tenant;
        var app = PublicClientApplicationBuilder
            .Create(_options.ClientId)
            .WithAuthority($"https://login.microsoftonline.com/{tenant}")
            .WithDefaultRedirectUri()
            .Build();

        var cacheDirectory = Path.Combine(_options.ResolveDataPath(), "tokens");
        Directory.CreateDirectory(cacheDirectory);

        // Windows: DPAPI. macOS: keychain. Linux (the container): a plain file on a volume only this
        // pod mounts, because there is no keyring to unlock.
        var storage = new StorageCreationPropertiesBuilder($"{account}.bin", cacheDirectory)
            .WithLinuxUnprotectedFile()
            .WithMacKeyChain("onedrive-mcp", $"msal-{account}")
            .Build();

        var cacheHelper = await MsalCacheHelper.CreateAsync(storage);
        cacheHelper.RegisterCache(app.UserTokenCache);
        return app;
    }
}
