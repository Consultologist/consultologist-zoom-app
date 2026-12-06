using System.Net;

using Consultologist.ZoomApp.Approvals;
using Consultologist.ZoomApp.Core.Zoom;
using Consultologist.ZoomApp.Zoom;

using Microsoft.AspNetCore.Mvc.Testing;

using Xunit;

namespace Consultologist.ZoomApp.Tests;

/// <summary>
/// The connect callback end to end: which Zoom accounts it keeps a token for, the
/// request a fixable refusal leaves, and the operator's approve, reject and
/// withdraw, which act on what the callback stored.
/// </summary>
public class ZoomConnectTests
{
    private const string Clinic = "clinic-tenant";
    private const string Personal = ZoomAccountGate.PersonalAccountsTenant;

    private static Task<HttpResponseMessage> Connect(ZoomAppFactory factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false })
            .GetAsync("/zoom/callback?code=the-code&state=clinician-1");

    private static async Task<string> RefusalReference(HttpResponseMessage response)
    {
        var page = await response.Content.ReadAsStringAsync();
        var match = System.Text.RegularExpressions.Regex.Match(page, "reference ([A-Z0-9]{4}-[A-Z0-9]{4})");
        Assert.True(match.Success, page);
        return match.Groups[1].Value;
    }

    private static async Task<(int Code, string Output)> Operator(ZoomAppFactory factory, params string[] args)
    {
        var output = new StringWriter();
        var code = await OperatorCommand.RunAsync(args, factory.Approvals, factory.Tokens, output);
        return (code, output.ToString());
    }

    [Fact]
    public async Task A_personal_account_connects_a_Microsoft_Zoom_account_with_its_email()
    {
        await using var factory = new ZoomAppFactory { SigninTenantId = Personal, ZoomLoginTypes = new[] { 27 } };

        var response = await Connect(factory);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.NotNull(await factory.Tokens.GetAsync("clinician-1"));
        Assert.Equal(new ZoomTokenGrant(Personal, ZoomAccountGate.ByPersonalAccount), await factory.Tokens.GetGrantAsync("clinician-1"));
    }

    [Theory]
    [InlineData(Personal, 101, "dr.smith@clinic.example", "personal Microsoft account")]
    [InlineData(Personal, 1, "dr.smith@clinic.example", "personal Microsoft account")]
    [InlineData(Clinic, 1, "dr.smith@clinic.example", "single sign-on")]
    [InlineData(Clinic, 101, "someone.else@clinic.example", "the one you signed in to Consultologist with")]
    public async Task A_refusal_no_approval_can_fix_keeps_nothing_and_leaves_no_request(string tenant, int loginType, string email, string says)
    {
        await using var factory = new ZoomAppFactory { SigninTenantId = tenant, ZoomLoginTypes = new[] { loginType }, ZoomUserEmail = email };

        var response = await Connect(factory);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync();
        Assert.Contains(says, page);
        Assert.DoesNotContain("reference", page);
        Assert.Null(await factory.Tokens.GetAsync("clinician-1"));
        Assert.Empty(await factory.Approvals.PendingAsync());
    }

    [Fact]
    public async Task A_signin_without_a_tenant_is_refused()
    {
        await using var factory = new ZoomAppFactory { SigninTenantId = null, ZoomLoginTypes = new[] { 101 } };

        var response = await Connect(factory);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null(await factory.Tokens.GetAsync("clinician-1"));
    }

    [Fact]
    public async Task An_unpaired_SSO_connect_is_refused_with_a_reference_and_the_support_address()
    {
        await using var factory = new ZoomAppFactory { SigninTenantId = Clinic, ZoomLoginTypes = new[] { 101 }, SupportEmail = "support@example.test" };

        var response = await Connect(factory);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var page = await response.Content.ReadAsStringAsync();
        Assert.Contains("isn", page); // "isn't linked", HTML-encoded apostrophe
        Assert.Contains("email support@example.test and quote the reference", page);
        Assert.Null(await factory.Tokens.GetAsync("clinician-1"));

        var request = Assert.Single(await factory.Approvals.PendingAsync());
        Assert.Equal(await RefusalReference(response), request.Reference);
        Assert.Equal(ConnectRequestKind.OrganisationPairing, request.Kind);
        Assert.Equal((Clinic, "zoom-account-1", "dr.smith@clinic.example"), (request.TenantId, request.ZoomAccountId, request.Email));
    }

    [Fact]
    public async Task Connecting_again_before_approval_keeps_the_same_reference()
    {
        await using var factory = new ZoomAppFactory { SigninTenantId = Clinic, ZoomLoginTypes = new[] { 101 } };

        var first = await RefusalReference(await Connect(factory));
        var second = await RefusalReference(await Connect(factory));

        Assert.Equal(first, second);
        Assert.Single(await factory.Approvals.PendingAsync());
    }

    [Fact]
    public async Task Approving_a_pairing_lets_the_SSO_account_connect()
    {
        await using var factory = new ZoomAppFactory { SigninTenantId = Clinic, ZoomLoginTypes = new[] { 101 } };
        var reference = await RefusalReference(await Connect(factory));

        var (code, output) = await Operator(factory, "approve", reference.ToLowerInvariant().Replace("-", "")); // typed loosely

        Assert.Equal(0, code);
        Assert.Contains("paired with Zoom account zoom-account-1", output);
        Assert.Empty(await factory.Approvals.PendingAsync());

        var response = await Connect(factory);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(new ZoomTokenGrant(Clinic, ZoomAccountGate.ByOrganisationPairing), await factory.Tokens.GetGrantAsync("clinician-1"));
    }

    [Fact]
    public async Task A_work_Microsoft_account_needs_its_own_exception_even_when_the_organisation_is_paired()
    {
        await using var factory = new ZoomAppFactory { SigninTenantId = Clinic, ZoomLoginTypes = new[] { 27 } };
        await factory.Approvals.ApproveAsync(await factory.Approvals.RequestAsync(
            ConnectRequestKind.OrganisationPairing, "colleague", Clinic, "zoom-account-1", "colleague@clinic.example"));

        var response = await Connect(factory);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("needs approval first", await response.Content.ReadAsStringAsync());
        var reference = await RefusalReference(response);
        Assert.Equal(ConnectRequestKind.WorkMicrosoftException, Assert.Single(await factory.Approvals.PendingAsync()).Kind);

        await Operator(factory, "approve", reference);

        Assert.Equal(HttpStatusCode.Redirect, (await Connect(factory)).StatusCode);
        Assert.Equal(new ZoomTokenGrant(Clinic, ZoomAccountGate.ByException), await factory.Tokens.GetGrantAsync("clinician-1"));
    }

    [Fact]
    public async Task Withdrawing_a_pairing_deletes_the_tokens_it_allowed_and_refuses_the_next_connect()
    {
        await using var factory = new ZoomAppFactory { SigninTenantId = Clinic, ZoomLoginTypes = new[] { 101 } };
        var reference = await RefusalReference(await Connect(factory));
        await Operator(factory, "approve", reference);
        await Connect(factory);
        // A colleague in the same organisation on an exception, and a clinician in another organisation.
        await factory.Tokens.StoreAsync("colleague", new ZoomTokenSet("c", "r", DateTimeOffset.UtcNow.AddHours(1)), new ZoomTokenGrant(Clinic, ZoomAccountGate.ByException));
        await factory.Tokens.StoreAsync("elsewhere", new ZoomTokenSet("e", "r", DateTimeOffset.UtcNow.AddHours(1)), new ZoomTokenGrant("other-tenant", ZoomAccountGate.ByOrganisationPairing));

        var (code, output) = await Operator(factory, "withdraw", reference);

        Assert.Equal(0, code);
        Assert.Contains("Deleted 1 stored Zoom token", output);
        Assert.Null(await factory.Tokens.GetAsync("clinician-1"));
        Assert.NotNull(await factory.Tokens.GetAsync("colleague"));
        Assert.NotNull(await factory.Tokens.GetAsync("elsewhere"));
        Assert.Equal(HttpStatusCode.Forbidden, (await Connect(factory)).StatusCode);
    }

    [Fact]
    public async Task Withdrawing_an_exception_deletes_only_that_clinicians_token()
    {
        await using var factory = new ZoomAppFactory { SigninTenantId = Clinic, ZoomLoginTypes = new[] { 27 } };
        var reference = await RefusalReference(await Connect(factory));
        await Operator(factory, "approve", reference);
        await Connect(factory);
        await factory.Tokens.StoreAsync("colleague", new ZoomTokenSet("c", "r", DateTimeOffset.UtcNow.AddHours(1)), new ZoomTokenGrant(Clinic, ZoomAccountGate.ByException));

        var (_, output) = await Operator(factory, "withdraw", reference);

        Assert.Contains("Deleted 1 stored Zoom token", output);
        Assert.Null(await factory.Tokens.GetAsync("clinician-1"));
        Assert.NotNull(await factory.Tokens.GetAsync("colleague"));
    }

    [Fact]
    public async Task Re_pairing_an_organisation_with_another_Zoom_account_deletes_the_old_pairings_tokens()
    {
        await using var factory = new ZoomAppFactory { SigninTenantId = Clinic, ZoomLoginTypes = new[] { 101 } };
        await Operator(factory, "approve", await RefusalReference(await Connect(factory)));
        await Connect(factory);
        Assert.NotNull(await factory.Tokens.GetAsync("clinician-1"));

        var next = await factory.Approvals.RequestAsync(ConnectRequestKind.OrganisationPairing, "colleague", Clinic, "zoom-account-2", "colleague@clinic.example");
        var (_, output) = await Operator(factory, "approve", next);

        Assert.Contains("deleted 1 stored Zoom token", output);
        Assert.Null(await factory.Tokens.GetAsync("clinician-1"));
        Assert.Equal(HttpStatusCode.Forbidden, (await Connect(factory)).StatusCode); // zoom-account-1 is no longer the clinic's
    }

    [Fact]
    public async Task Rejecting_removes_the_request_and_approves_nothing()
    {
        await using var factory = new ZoomAppFactory { SigninTenantId = Clinic, ZoomLoginTypes = new[] { 101 } };
        var reference = await RefusalReference(await Connect(factory));

        var (code, _) = await Operator(factory, "reject", reference);

        Assert.Equal(0, code);
        Assert.Empty(await factory.Approvals.PendingAsync());
        Assert.Empty(await factory.Approvals.ApprovedAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await Connect(factory)).StatusCode);
    }

    [Fact]
    public async Task List_shows_pending_requests_and_approvals()
    {
        await using var factory = new ZoomAppFactory { SigninTenantId = Clinic, ZoomLoginTypes = new[] { 101 } };
        var pending = await RefusalReference(await Connect(factory));
        var approved = await factory.Approvals.RequestAsync(ConnectRequestKind.WorkMicrosoftException, "colleague", Clinic, "zoom-account-9", "colleague@clinic.example");
        await factory.Approvals.ApproveAsync(approved);

        var (code, output) = await Operator(factory, "list");

        Assert.Equal(0, code);
        Assert.Contains($"{pending}", output);
        Assert.Contains("pair organisation", output);
        Assert.Contains($"{approved}", output);
        Assert.Contains("colleague@clinic.example may connect Zoom account zoom-account-9", output);
    }

    [Theory]
    [InlineData("approve", "ZZZZ-ZZZZ")]
    [InlineData("reject", "ZZZZ-ZZZZ")]
    [InlineData("withdraw", "ZZZZ-ZZZZ")]
    public async Task An_unknown_reference_fails(string verb, string reference)
    {
        await using var factory = new ZoomAppFactory();

        var (code, _) = await Operator(factory, verb, reference);

        Assert.Equal(1, code);
    }

    [Theory]
    [InlineData]
    [InlineData("approve")]
    [InlineData("delete", "ABCD-EFGH")]
    public async Task Anything_else_prints_the_usage(params string[] args)
    {
        await using var factory = new ZoomAppFactory();

        var (code, output) = await Operator(factory, args);

        Assert.Equal(2, code);
        Assert.Contains("Usage:", output);
    }

    [Fact]
    public async Task A_refresh_keeps_the_grant()
    {
        var store = new InMemoryClinicianZoomTokens();
        await store.StoreAsync("c", new ZoomTokenSet("a", "r", DateTimeOffset.UtcNow), new ZoomTokenGrant(Clinic, ZoomAccountGate.ByException));

        await store.StoreAsync("c", new ZoomTokenSet("b", "r2", DateTimeOffset.UtcNow.AddHours(1)));

        Assert.Equal("b", (await store.GetAsync("c"))!.AccessToken);
        Assert.Equal(new ZoomTokenGrant(Clinic, ZoomAccountGate.ByException), await store.GetGrantAsync("c"));
    }
}
