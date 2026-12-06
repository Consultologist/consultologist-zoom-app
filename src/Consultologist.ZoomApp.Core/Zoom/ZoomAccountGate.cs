namespace Consultologist.ZoomApp.Core.Zoom;

/// <summary>The connected Zoom account, as Zoom's <c>GET users/me</c> describes it.</summary>
/// <param name="Email">The account's email.</param>
/// <param name="LoginTypes">How the account signs in to Zoom (Zoom's <c>login_types</c>).</param>
public sealed record ZoomUser(string? Email, IReadOnlyList<int> LoginTypes);

/// <summary>Whether a Zoom account may be connected; <see cref="Refusal"/> says why not.</summary>
public sealed record ZoomAccountDecision(bool Allowed, string? Refusal);

/// <summary>
/// Which Zoom account a clinician may connect. It must sign in to Zoom with
/// Microsoft or with single sign-on (an organisation's identity provider, usually
/// Entra), and its email must be one of the addresses on the clinician's
/// Consultologist sign-in — so the transcripts the app reads are the clinician's
/// own. The sign-in method is judged first.
/// </summary>
public static class ZoomAccountGate
{
    /// <summary>Zoom's <c>login_types</c> value for Microsoft OAuth.</summary>
    public const int MicrosoftOAuth = 27;

    /// <summary>Zoom's <c>login_types</c> value for single sign-on (SSO).</summary>
    public const int SingleSignOn = 101;

    public const string NotMicrosoftOrSso =
        "This Zoom account signs in with neither Microsoft nor your organisation's single sign-on. Connect a Zoom account that does.";

    public const string EmailMismatch =
        "This Zoom account's email isn't the one you signed in to Consultologist with. Connect the Zoom account that uses the same email.";

    /// <param name="user">The Zoom account.</param>
    /// <param name="signinEmails">The addresses on the Consultologist sign-in (its email, preferred username and UPN claims); blanks are ignored.</param>
    public static ZoomAccountDecision Check(ZoomUser user, IEnumerable<string?> signinEmails)
    {
        if (!user.LoginTypes.Contains(MicrosoftOAuth) && !user.LoginTypes.Contains(SingleSignOn))
        {
            return new ZoomAccountDecision(false, NotMicrosoftOrSso);
        }

        var zoomEmail = user.Email?.Trim();
        var matches = !string.IsNullOrEmpty(zoomEmail)
            && signinEmails.Any(e => !string.IsNullOrWhiteSpace(e)
                && string.Equals(e.Trim(), zoomEmail, StringComparison.OrdinalIgnoreCase));

        return matches ? new ZoomAccountDecision(true, null) : new ZoomAccountDecision(false, EmailMismatch);
    }
}
