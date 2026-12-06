using Consultologist.ZoomApp.Core.Zoom;

using Xunit;

namespace Consultologist.ZoomApp.Tests;

/// <summary>
/// Which Zoom accounts a clinician may connect: one that signs in to Zoom with
/// Microsoft (login type 27) or single sign-on (101), and whose email is one of
/// the addresses on the clinician's Consultologist (Entra) sign-in.
/// </summary>
public class ZoomAccountGateTests
{
    private static readonly string?[] Signin = { "dr.smith@clinic.example" };

    [Theory]
    [InlineData(27)]  // Microsoft OAuth
    [InlineData(101)] // Single sign-on
    public void A_Microsoft_or_SSO_account_with_the_same_email_is_allowed(int loginType)
    {
        var decision = ZoomAccountGate.Check(new ZoomUser("dr.smith@clinic.example", new[] { loginType }), Signin);

        Assert.True(decision.Allowed);
        Assert.Null(decision.Refusal);
    }

    [Theory]
    [InlineData(0)]   // Facebook
    [InlineData(1)]   // Google
    [InlineData(24)]  // Apple
    [InlineData(100)] // Zoom work email (password)
    [InlineData(99)]  // API user
    public void An_account_that_signs_in_another_way_is_refused(int loginType)
    {
        var decision = ZoomAccountGate.Check(new ZoomUser("dr.smith@clinic.example", new[] { loginType }), Signin);

        Assert.False(decision.Allowed);
        Assert.Equal(ZoomAccountGate.NotMicrosoftOrSso, decision.Refusal);
    }

    [Fact]
    public void An_account_with_no_login_types_is_refused()
    {
        var decision = ZoomAccountGate.Check(new ZoomUser("dr.smith@clinic.example", Array.Empty<int>()), Signin);

        Assert.Equal(ZoomAccountGate.NotMicrosoftOrSso, decision.Refusal);
    }

    [Fact]
    public void One_allowed_login_type_among_others_is_enough()
    {
        var decision = ZoomAccountGate.Check(new ZoomUser("dr.smith@clinic.example", new[] { 100, 101 }), Signin);

        Assert.True(decision.Allowed);
    }

    [Fact]
    public void The_email_match_ignores_case_and_surrounding_space()
    {
        var decision = ZoomAccountGate.Check(new ZoomUser(" Dr.Smith@Clinic.Example ", new[] { 27 }), Signin);

        Assert.True(decision.Allowed);
    }

    [Fact]
    public void Any_of_the_signins_addresses_may_match()
    {
        var decision = ZoomAccountGate.Check(
            new ZoomUser("d.smith@clinic.example", new[] { 101 }),
            new[] { null, "dr.smith@clinic.example", "d.smith@clinic.example" });

        Assert.True(decision.Allowed);
    }

    [Fact]
    public void A_different_email_is_refused()
    {
        var decision = ZoomAccountGate.Check(new ZoomUser("someone.else@clinic.example", new[] { 27 }), Signin);

        Assert.False(decision.Allowed);
        Assert.Equal(ZoomAccountGate.EmailMismatch, decision.Refusal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A_Zoom_account_with_no_email_is_refused(string? email)
    {
        var decision = ZoomAccountGate.Check(new ZoomUser(email, new[] { 27 }), Signin);

        Assert.Equal(ZoomAccountGate.EmailMismatch, decision.Refusal);
    }

    [Fact]
    public void A_signin_with_no_address_matches_nothing()
    {
        var decision = ZoomAccountGate.Check(new ZoomUser("dr.smith@clinic.example", new[] { 27 }), new string?[] { null, " " });

        Assert.Equal(ZoomAccountGate.EmailMismatch, decision.Refusal);
    }

    [Fact]
    public void The_login_type_is_judged_before_the_email()
    {
        var decision = ZoomAccountGate.Check(new ZoomUser("someone.else@clinic.example", new[] { 1 }), Signin);

        Assert.Equal(ZoomAccountGate.NotMicrosoftOrSso, decision.Refusal);
    }
}
