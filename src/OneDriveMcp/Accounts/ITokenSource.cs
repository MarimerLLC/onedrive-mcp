namespace OneDriveMcp.Accounts;

/// <summary>Gets Graph access tokens for configured accounts. Never starts an interactive sign-in.</summary>
public interface ITokenSource
{
    /// <summary>Whether the account has a usable cached sign-in, and as whom.</summary>
    Task<SignInState> GetStateAsync(string account, CancellationToken cancellationToken);

    /// <summary>
    /// A Graph access token for the account, refreshed silently when needed.
    /// </summary>
    /// <exception cref="NotSignedInException">The account has no cached sign-in, or it expired.</exception>
    Task<string> GetAccessTokenAsync(string account, CancellationToken cancellationToken);
}

/// <param name="TenantId">
/// The signed-in identity's home tenant. <see cref="MsaTenantId"/> means a personal Microsoft account.
/// </param>
public sealed record SignInState(bool SignedIn, string? Username, string? TenantId = null)
{
    /// <summary>The tenant every personal Microsoft account belongs to.</summary>
    public const string MsaTenantId = "9188040d-6c67-4c5b-b112-36a304b66dad";

    public bool IsPersonal => string.Equals(TenantId, MsaTenantId, StringComparison.OrdinalIgnoreCase);
}

/// <summary>The account needs an operator to run <c>onedrive-mcp signin</c>.</summary>
public sealed class NotSignedInException(string account, Exception? inner = null)
    : Exception(
        $"OneDrive account '{account}' is not signed in, or its sign-in has expired. " +
        $"An operator must run: onedrive-mcp signin {account}",
        inner)
{
    public string Account { get; } = account;
}
