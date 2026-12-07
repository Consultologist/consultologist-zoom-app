using Consultologist.ZoomApp.Core.Zoom;

using Xunit;

namespace Consultologist.ZoomApp.Tests;

/// <summary>
/// Which Zoom accounts a clinician may connect. Personal Consultologist accounts
/// connect a Zoom account that signs in with Microsoft (27); organisational ones
/// connect one that signs in with single sign-on (101) and belongs to the Zoom
/// account paired with their organisation, or, as an approved exception, one
/// that signs in with Microsoft. The email always matches the sign-in.
/// </summary>
public class ZoomAccountGateTests
{
    private const string Personal = ZoomAccountGate.PersonalAccountsTenant;
    private const string Clinic = "clinic-tenant";
    private const string Email = "dr.smith@clinic.example";
    private const string ClinicZoom = "clinic-zoom-account";

    private static ClinicianSignin Signin(string? tenant, params string?[] emails) =>
        new(tenant, emails.Length == 0 ? new string?[] { Email } : emails);

    private static ZoomUser Zoom(int loginType, string? email = Email, string? account = ClinicZoom) =>
        new(email, new[] { loginType }, account);

    private static readonly ZoomApprovalsFor Paired = new(ClinicZoom, null);
    private static readonly ZoomApprovalsFor Excepted = new(null, ClinicZoom);

    // ----- a Zoom account with another way in -----

    // Every allowed connection signs in to Zoom through Microsoft (27) or SSO (101),
    // so getting into Zoom as that user means passing their Microsoft sign-in. An
    // account that also has another way in (a Zoom password 100, Google 1, Apple 24,
    // Facebook 0, ...) could be signed in to without it, and the panel trusts Zoom's
    // sign-in. No approval can let it through.
    public static TheoryData<string, int[], ZoomApprovalsFor> OtherWaysIn => new()
    {
        { Personal, new[] { 27, 100 }, ZoomApprovalsFor.None },
        { Personal, new[] { 1, 27 }, ZoomApprovalsFor.None },
        { Clinic, new[] { 101, 100 }, Paired },
        { Clinic, new[] { 27, 24 }, Excepted },
        { Clinic, new[] { 101, 27, 0 }, Paired },
    };

    [Theory]
    [MemberData(nameof(OtherWaysIn))]
    public void A_Zoom_account_with_another_way_in_is_refused_without_a_request(string tenant, int[] loginTypes, ZoomApprovalsFor approvals)
    {
        var decision = ZoomAccountGate.Check(new ZoomUser(Email, loginTypes, ClinicZoom), Signin(tenant), approvals);

        Assert.False(decision.Allowed);
        Assert.Equal(ZoomAccountGate.HasAnotherWayIn, decision.Refusal);
        Assert.Null(decision.Request);
    }

    [Theory]
    [InlineData(new[] { 101, 27 })]
    [InlineData(new[] { 27, 101 })]
    public void Microsoft_and_SSO_together_are_not_another_way_in(int[] loginTypes)
    {
        var decision = ZoomAccountGate.Check(new ZoomUser(Email, loginTypes, ClinicZoom), Signin(Clinic), Paired);

        Assert.True(decision.Allowed);
    }

    // ----- personal Consultologist accounts -----

    [Fact]
    public void Personal_with_a_Microsoft_Zoom_account_and_the_same_email_is_allowed()
    {
        var decision = ZoomAccountGate.Check(Zoom(27), Signin(Personal), ZoomApprovalsFor.None);

        Assert.True(decision.Allowed);
        Assert.Equal(ZoomAccountGate.ByPersonalAccount, decision.AllowedBy);
    }

    [Fact]
    public void Personal_tenant_is_recognised_whatever_its_case()
    {
        Assert.True(ZoomAccountGate.Check(Zoom(27), Signin(Personal.ToUpperInvariant()), ZoomApprovalsFor.None).Allowed);
    }

    [Theory]
    [InlineData(101)] // SSO
    [InlineData(1)]   // Google
    [InlineData(24)]  // Apple
    [InlineData(100)] // Zoom email and password
    public void Personal_with_any_other_Zoom_sign_in_is_refused_with_nothing_to_approve(int loginType)
    {
        var decision = ZoomAccountGate.Check(Zoom(loginType), Signin(Personal), new ZoomApprovalsFor(ClinicZoom, ClinicZoom));

        Assert.False(decision.Allowed);
        Assert.Equal(ZoomAccountGate.PersonalNeedsMicrosoft, decision.Refusal);
        Assert.Null(decision.Request);
    }

    [Fact]
    public void Personal_with_a_different_email_is_refused()
    {
        var decision = ZoomAccountGate.Check(Zoom(27, "someone.else@example.com"), Signin(Personal), ZoomApprovalsFor.None);

        Assert.Equal(ZoomAccountGate.EmailMismatch, decision.Refusal);
        Assert.Null(decision.Request);
    }

    // ----- organisational accounts, the SSO path -----

    [Fact]
    public void Organisation_with_SSO_in_the_paired_Zoom_account_is_allowed()
    {
        var decision = ZoomAccountGate.Check(Zoom(101), Signin(Clinic), Paired);

        Assert.True(decision.Allowed);
        Assert.Equal(ZoomAccountGate.ByOrganisationPairing, decision.AllowedBy);
    }

    [Fact]
    public void Organisation_with_SSO_but_no_pairing_is_refused_with_a_pairing_request()
    {
        var decision = ZoomAccountGate.Check(Zoom(101), Signin(Clinic), ZoomApprovalsFor.None);

        Assert.Equal(ZoomAccountGate.OrganisationNotPaired, decision.Refusal);
        Assert.Equal(ConnectRequestKind.OrganisationPairing, decision.Request);
    }

    [Fact]
    public void Organisation_with_SSO_in_another_Zoom_account_is_refused_with_a_pairing_request()
    {
        var decision = ZoomAccountGate.Check(Zoom(101, account: "another-zoom-account"), Signin(Clinic), Paired);

        Assert.Equal(ZoomAccountGate.NotThePairedAccount, decision.Refusal);
        Assert.Equal(ConnectRequestKind.OrganisationPairing, decision.Request);
    }

    [Fact]
    public void A_per_user_exception_does_not_stand_in_for_the_pairing_on_the_SSO_path()
    {
        var decision = ZoomAccountGate.Check(Zoom(101), Signin(Clinic), Excepted);

        Assert.Equal(ZoomAccountGate.OrganisationNotPaired, decision.Refusal);
    }

    [Fact]
    public void An_account_with_both_SSO_and_Microsoft_is_judged_on_the_SSO_path()
    {
        var decision = ZoomAccountGate.Check(new ZoomUser(Email, new[] { 27, 101 }, ClinicZoom), Signin(Clinic), Paired);

        Assert.Equal(ZoomAccountGate.ByOrganisationPairing, decision.AllowedBy);
    }

    // ----- organisational accounts, the work-Microsoft exception -----

    [Fact]
    public void Organisation_with_Microsoft_and_no_exception_is_refused_with_an_exception_request()
    {
        var decision = ZoomAccountGate.Check(Zoom(27), Signin(Clinic), Paired); // the pairing alone doesn't admit 27

        Assert.Equal(ZoomAccountGate.WorkMicrosoftNeedsApproval, decision.Refusal);
        Assert.Equal(ConnectRequestKind.WorkMicrosoftException, decision.Request);
    }

    [Fact]
    public void Organisation_with_Microsoft_and_the_approved_exception_is_allowed()
    {
        var decision = ZoomAccountGate.Check(Zoom(27), Signin(Clinic), Excepted);

        Assert.True(decision.Allowed);
        Assert.Equal(ZoomAccountGate.ByException, decision.AllowedBy);
    }

    [Fact]
    public void An_exception_for_another_Zoom_account_does_not_admit_this_one()
    {
        var decision = ZoomAccountGate.Check(Zoom(27, account: "another-zoom-account"), Signin(Clinic), Excepted);

        Assert.Equal(ConnectRequestKind.WorkMicrosoftException, decision.Request);
    }

    // ----- refusals no approval can fix -----

    [Theory]
    [InlineData(0)]   // Facebook
    [InlineData(1)]   // Google
    [InlineData(24)]  // Apple
    [InlineData(100)] // Zoom email and password
    public void Organisation_with_any_other_Zoom_sign_in_is_refused_with_nothing_to_approve(int loginType)
    {
        var decision = ZoomAccountGate.Check(Zoom(loginType), Signin(Clinic), new ZoomApprovalsFor(ClinicZoom, ClinicZoom));

        Assert.Equal(ZoomAccountGate.OrganisationNeedsSso, decision.Refusal);
        Assert.Null(decision.Request);
    }

    [Theory]
    [InlineData(27)]
    [InlineData(101)]
    public void Organisation_with_a_different_email_is_refused_before_any_approval_is_asked(int loginType)
    {
        var decision = ZoomAccountGate.Check(Zoom(loginType, "someone.else@clinic.example"), Signin(Clinic), new ZoomApprovalsFor(ClinicZoom, ClinicZoom));

        Assert.Equal(ZoomAccountGate.EmailMismatch, decision.Refusal);
        Assert.Null(decision.Request);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void A_signin_with_no_tenant_is_refused(string? tenant)
    {
        var decision = ZoomAccountGate.Check(Zoom(101), Signin(tenant), Paired);

        Assert.Equal(ZoomAccountGate.UnknownOrganisation, decision.Refusal);
        Assert.Null(decision.Request);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public void An_organisational_connect_with_no_Zoom_account_id_is_refused_with_nothing_to_approve(string? account)
    {
        var decision = ZoomAccountGate.Check(Zoom(101, account: account), Signin(Clinic), Paired);

        Assert.Equal(ZoomAccountGate.UnknownZoomAccount, decision.Refusal);
        Assert.Null(decision.Request);
    }

    // ----- the email match -----

    [Fact]
    public void The_email_match_ignores_case_and_surrounding_space()
    {
        Assert.True(ZoomAccountGate.Check(Zoom(27, " Dr.Smith@Clinic.Example "), Signin(Personal), ZoomApprovalsFor.None).Allowed);
    }

    [Fact]
    public void Any_of_the_signins_addresses_may_match()
    {
        var decision = ZoomAccountGate.Check(
            Zoom(101, "d.smith@clinic.example"), Signin(Clinic, null, Email, "d.smith@clinic.example"), Paired);

        Assert.True(decision.Allowed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_Zoom_account_with_no_email_is_refused(string? email)
    {
        Assert.Equal(ZoomAccountGate.EmailMismatch, ZoomAccountGate.Check(Zoom(27, email), Signin(Personal), ZoomApprovalsFor.None).Refusal);
    }

    [Fact]
    public void A_signin_with_no_address_matches_nothing()
    {
        Assert.Equal(ZoomAccountGate.EmailMismatch, ZoomAccountGate.Check(Zoom(27), Signin(Personal, null, " "), ZoomApprovalsFor.None).Refusal);
    }
}
