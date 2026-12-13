using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Server;
using OneDriveMcp.Accounts;

namespace OneDriveMcp.Tools;

[McpServerToolType]
public sealed class AccountTools(AccountResolver accounts, ITokenSource tokens)
{
    [McpServerTool(Name = "list_accounts", Title = "List OneDrive accounts",
        ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Lists the OneDrive accounts this server can reach, by the name every other tool takes in " +
        "its 'account' argument. Shows whether each is a work or personal account and whether it is " +
        "signed in. An account that is not signed in needs an operator; you cannot sign it in.")]
    public async Task<string> ListAccounts(CancellationToken cancellationToken)
    {
        var result = new List<AccountSummary>();
        foreach (var name in accounts.Names.Order(StringComparer.Ordinal))
        {
            var state = await tokens.GetStateAsync(name, cancellationToken);
            result.Add(new AccountSummary(name, accounts.KindOf(name), state.SignedIn, state.Username));
        }

        return JsonSerializer.Serialize(new { accounts = result }, ToolJson.Options);
    }

    private sealed record AccountSummary(string Name, string Kind, bool SignedIn, string? Username);
}
