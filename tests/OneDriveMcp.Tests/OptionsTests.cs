using Microsoft.Extensions.Options;
using ModelContextProtocol;
using OneDriveMcp.Accounts;
using OneDriveMcp.Security;

namespace OneDriveMcp.Tests;

[TestClass]
public sealed class OptionsTests
{
    private static OneDriveOptions Valid() => new()
    {
        ClientId = "00000000-0000-0000-0000-000000000001",
        Accounts = new(StringComparer.OrdinalIgnoreCase)
        {
            ["personal"] = new() { Tenant = "consumers" },
            ["marimer"] = new() { Tenant = "organizations", LoginHint = "someone@example.com" },
        },
    };

    [TestMethod]
    public void Valid_options_pass() =>
        Assert.IsTrue(new OneDriveOptionsValidator().Validate(null, Valid()).Succeeded);

    [TestMethod]
    [DataRow("")]
    [DataRow("not-a-guid")]
    public void Client_id_must_be_a_guid(string clientId)
    {
        var options = Valid();
        options.ClientId = clientId;
        var result = new OneDriveOptionsValidator().Validate(null, options);
        StringAssert.Contains(result.FailureMessage, "ClientId");
    }

    [TestMethod]
    public void At_least_one_account_is_required()
    {
        var options = Valid();
        options.Accounts.Clear();
        StringAssert.Contains(new OneDriveOptionsValidator().Validate(null, options).FailureMessage, "at least one account");
    }

    [TestMethod]
    [DataRow("Work")]
    [DataRow("has space")]
    [DataRow("-leading")]
    public void Account_names_are_lowercase_slugs(string name)
    {
        var options = Valid();
        options.Accounts[name] = new() { Tenant = "consumers" };
        StringAssert.Contains(new OneDriveOptionsValidator().Validate(null, options).FailureMessage, name);
    }

    [TestMethod]
    public void Tenant_is_required()
    {
        var options = Valid();
        options.Accounts["personal"].Tenant = " ";
        StringAssert.Contains(new OneDriveOptionsValidator().Validate(null, options).FailureMessage, "Tenant");
    }

    [TestMethod]
    public void Short_api_keys_are_rejected()
    {
        var result = new McpOptionsValidator().Validate(null, new McpOptions { ApiKeys = ["short"] });
        StringAssert.Contains(result.FailureMessage, "32 characters");
    }

    [TestMethod]
    public void No_keys_is_fine_when_keys_are_not_required() =>
        Assert.IsTrue(new McpOptionsValidator().Validate(null, new McpOptions { RequireApiKey = false }).Succeeded);

    [TestMethod]
    public void A_single_account_may_be_left_out()
    {
        var options = Valid();
        options.Accounts.Remove("marimer");
        Assert.AreEqual("personal", new AccountResolver(Options.Create(options)).Resolve(null));
    }

    [TestMethod]
    public void Several_accounts_make_the_name_required()
    {
        var ex = Assert.ThrowsExactly<McpException>(() => new AccountResolver(Options.Create(Valid())).Resolve(""));
        StringAssert.Contains(ex.Message, "personal");
        StringAssert.Contains(ex.Message, "marimer");
    }

    [TestMethod]
    public void Unknown_accounts_list_the_configured_ones()
    {
        var ex = Assert.ThrowsExactly<McpException>(() => new AccountResolver(Options.Create(Valid())).Resolve("xebia"));
        StringAssert.Contains(ex.Message, "Unknown account 'xebia'");
    }

    [TestMethod]
    public void Account_names_match_case_insensitively() =>
        Assert.AreEqual("marimer", new AccountResolver(Options.Create(Valid())).Resolve(" Marimer "));

    [TestMethod]
    [DataRow("consumers", "personal")]
    [DataRow("organizations", "work")]
    [DataRow("common", "any")]
    [DataRow("67a89551-8ce9-4b3a-84bf-51ab72cf2a47", "work")]
    public void Kind_follows_the_tenant(string tenant, string kind)
    {
        var options = Valid();
        options.Accounts["personal"].Tenant = tenant;
        Assert.AreEqual(kind, new AccountResolver(Options.Create(options)).KindOf("personal"));
    }
}
