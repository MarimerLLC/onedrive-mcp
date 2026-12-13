using Microsoft.Extensions.Options;
using MsalException = Microsoft.Identity.Client.MsalException;

namespace OneDriveMcp.Accounts;

/// <summary>
/// Operator commands, run inside the container:
/// <c>onedrive-mcp signin &lt;account&gt;</c>, <c>onedrive-mcp signout &lt;account&gt;</c> and
/// <c>onedrive-mcp status</c>.
/// </summary>
internal static class SignInCommand
{
    public static readonly string[] Verbs = ["signin", "signout", "status"];

    public static async Task<int> RunAsync(string[] args)
    {
        var verb = args[0].ToLowerInvariant();
        // Configuration switches (for example --OneDrive:DataPath=...) follow the verb and account.
        var configArgs = verb == "status" ? args[1..] : args.Length > 2 ? args[2..] : [];
        var builder = Host.CreateApplicationBuilder(configArgs);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddOneDriveAccounts(builder.Configuration);
        using var host = builder.Build();

        OneDriveOptions options;
        try
        {
            options = host.Services.GetRequiredService<IOptions<OneDriveOptions>>().Value;
        }
        catch (OptionsValidationException ex)
        {
            foreach (var failure in ex.Failures)
                Console.Error.WriteLine(failure);
            return 2;
        }

        var tokens = host.Services.GetRequiredService<MsalTokenSource>();
        var resolver = host.Services.GetRequiredService<AccountResolver>();

        if (verb == "status")
        {
            foreach (var name in resolver.Names.Order(StringComparer.Ordinal))
            {
                var state = await tokens.GetStateAsync(name, CancellationToken.None);
                Console.WriteLine(
                    $"{name,-16} {resolver.KindOf(name),-9} " +
                    (state.SignedIn ? $"signed in as {state.Username}" : "NOT signed in"));
            }
            return 0;
        }

        if (args.Length < 2 || !options.Accounts.ContainsKey(args[1]))
        {
            Console.Error.WriteLine($"Usage: onedrive-mcp {verb} <account>");
            Console.Error.WriteLine($"Accounts: {string.Join(", ", resolver.Names)}");
            return 2;
        }

        var account = resolver.Resolve(args[1]);
        if (verb == "signout")
        {
            await tokens.SignOutAsync(account);
            Console.WriteLine($"Removed the cached sign-in for '{account}'.");
            return 0;
        }

        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancel.Cancel(); };
        string username;
        try
        {
            username = await tokens.SignInWithDeviceCodeAsync(
                account,
                code =>
                {
                    Console.WriteLine(code.Message);
                    return Task.CompletedTask;
                },
                cancel.Token);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Sign-in cancelled.");
            return 1;
        }
        catch (MsalException ex)
        {
            // AADSTS700016 here usually means a brand-new app registration has not reached the
            // personal-account directory yet; it clears within minutes.
            Console.Error.WriteLine($"Sign-in for '{account}' failed ({ex.ErrorCode}): {ex.Message}");
            return 1;
        }

        var hint = options.Accounts[account].LoginHint;
        if (!string.IsNullOrWhiteSpace(hint) && !string.Equals(hint, username, StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine(
                $"Signed in as {username}, but '{account}' is configured for {hint}. " +
                "The server will not use this sign-in; run signin again with the right identity.");
            return 1;
        }

        Console.WriteLine($"Signed in '{account}' as {username}.");
        return 0;
    }
}
