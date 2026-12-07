namespace Consultologist.ZoomApp.Core.Zoom;

/// <summary>The connected Zoom account, as Zoom's <c>GET users/me</c> describes it.</summary>
/// <param name="Email">The account's email.</param>
/// <param name="LoginTypes">How the account signs in to Zoom (Zoom's <c>login_types</c>).</param>
/// <param name="AccountId">The Zoom account (organisation) the user belongs to (Zoom's <c>account_id</c>).</param>
public sealed record ZoomUser(string? Email, IReadOnlyList<int> LoginTypes, string? AccountId = null, string? Id = null);

/// <summary>The clinician's Consultologist (Entra) sign-in.</summary>
/// <param name="TenantId">The Entra tenant (<c>tid</c>); personal Microsoft accounts share <see cref="ZoomAccountGate.PersonalAccountsTenant"/>.</param>
/// <param name="Emails">The addresses on the sign-in (its email, preferred username and UPN claims); blanks are ignored.</param>
public sealed record ClinicianSignin(string? TenantId, IEnumerable<string?> Emails);

/// <summary>What the operator has approved that bears on this clinician.</summary>
/// <param name="PairedZoomAccountId">The Zoom account paired with the clinician's organisation (its Entra tenant), if any.</param>
/// <param name="ExceptionZoomAccountId">The Zoom account the clinician alone may connect with a work Microsoft sign-in, if approved.</param>
public sealed record ZoomApprovalsFor(string? PairedZoomAccountId, string? ExceptionZoomAccountId)
{
    public static readonly ZoomApprovalsFor None = new(null, null);
}

/// <summary>What an operator could approve to let a refused connection through.</summary>
public enum ConnectRequestKind
{
    /// <summary>Pair the clinician's organisation (Entra tenant) with this Zoom account.</summary>
    OrganisationPairing,

    /// <summary>Let this clinician connect this Zoom account, which signs in with a work Microsoft account rather than SSO.</summary>
    WorkMicrosoftException,
}

/// <summary>
/// Whether a Zoom account may be connected. <see cref="Refusal"/> says why not;
/// <see cref="Request"/> is set when an operator's approval could let it through,
/// and the refusal page then gives the clinician a reference to quote.
/// </summary>
/// <param name="AllowedBy">On success, what allowed it; recorded with the token so withdrawing that approval removes it.</param>
public sealed record ZoomAccountDecision(bool Allowed, string? Refusal, ConnectRequestKind? Request = null, string? AllowedBy = null);

/// <summary>
/// Which Zoom account a clinician may connect.
/// <list type="bullet">
///   <item>A <b>personal</b> Consultologist account (a personal Microsoft account) connects a Zoom
///   account that signs in with Microsoft and has the same email.</item>
///   <item>An <b>organisational</b> Consultologist account connects a Zoom account that signs in with
///   single sign-on, has the same email, and belongs to the Zoom account the operator paired
///   with the clinician's organisation.</item>
///   <item>As an approved exception, an organisational clinician connects a Zoom account that
///   signs in with Microsoft, has the same email, and is the one the operator approved for them.</item>
/// </list>
/// Every allowed account signs in to Zoom only through Microsoft or SSO: one that
/// also has another way in (a password, Google, ...) is refused, since the Zoom panel
/// trusts Zoom's sign-in. The sign-in method is judged first, then the email, then
/// the approval.
/// </summary>
public static class ZoomAccountGate
{
    /// <summary>Zoom's <c>login_types</c> value for Microsoft OAuth.</summary>
    public const int MicrosoftOAuth = 27;

    /// <summary>Zoom's <c>login_types</c> value for single sign-on (SSO).</summary>
    public const int SingleSignOn = 101;

    /// <summary>The Entra tenant every personal Microsoft account signs in through.</summary>
    public const string PersonalAccountsTenant = "9188040d-6c67-4c5b-b112-36a304b66dad";

    /// <summary>The <see cref="ZoomAccountDecision.AllowedBy"/> values.</summary>
    public const string ByPersonalAccount = "personal";
    public const string ByOrganisationPairing = "pairing";
    public const string ByException = "exception";

    public const string PersonalNeedsMicrosoft =
        "You signed in to Consultologist with a personal Microsoft account. Connect a Zoom account that signs in with that Microsoft account.";

    public const string OrganisationNeedsSso =
        "You signed in to Consultologist with your organisation's account. Connect a Zoom account that signs in with your organisation's single sign-on.";

    public const string EmailMismatch =
        "This Zoom account's email isn't the one you signed in to Consultologist with. Connect the Zoom account that uses the same email.";

    public const string OrganisationNotPaired =
        "Your organisation's Zoom account isn't linked to Consultologist yet.";

    public const string NotThePairedAccount =
        "This Zoom account isn't the one your organisation linked to Consultologist.";

    public const string WorkMicrosoftNeedsApproval =
        "Your organisation's Consultologist account connects a Zoom account that uses your organisation's single sign-on. This one signs in with Microsoft, which needs approval first.";

    public const string HasAnotherWayIn =
        "This Zoom account can also be signed in to without Microsoft, for example with a password or Google. In Zoom, remove the other sign-in methods, then connect again.";

    public const string UnknownOrganisation =
        "Your Consultologist sign-in didn't say which organisation it belongs to. Sign out, sign in again and retry.";

    public const string UnknownZoomAccount =
        "Zoom didn't say which Zoom account this is. Try connecting again.";

    public static ZoomAccountDecision Check(ZoomUser user, ClinicianSignin signin, ZoomApprovalsFor approvals)
    {
        var tenant = signin.TenantId?.Trim();
        if (string.IsNullOrEmpty(tenant))
        {
            return Refuse(UnknownOrganisation);
        }

        var microsoft = user.LoginTypes.Contains(MicrosoftOAuth);
        var sso = user.LoginTypes.Contains(SingleSignOn);

        if (string.Equals(tenant, PersonalAccountsTenant, StringComparison.OrdinalIgnoreCase))
        {
            if (!microsoft)
            {
                return Refuse(PersonalNeedsMicrosoft);
            }

            if (HasOtherSignIn(user))
            {
                return Refuse(HasAnotherWayIn);
            }

            return EmailMatches(user, signin) ? Allow(ByPersonalAccount) : Refuse(EmailMismatch);
        }

        if (!sso && !microsoft)
        {
            return Refuse(OrganisationNeedsSso);
        }

        if (HasOtherSignIn(user))
        {
            return Refuse(HasAnotherWayIn);
        }

        if (!EmailMatches(user, signin))
        {
            return Refuse(EmailMismatch);
        }

        var zoomAccount = user.AccountId?.Trim();
        if (string.IsNullOrEmpty(zoomAccount))
        {
            return Refuse(UnknownZoomAccount);
        }

        if (sso)
        {
            if (approvals.PairedZoomAccountId is not { } paired)
            {
                return Refuse(OrganisationNotPaired, ConnectRequestKind.OrganisationPairing);
            }

            return string.Equals(paired, zoomAccount, StringComparison.Ordinal)
                ? Allow(ByOrganisationPairing)
                : Refuse(NotThePairedAccount, ConnectRequestKind.OrganisationPairing);
        }

        return string.Equals(approvals.ExceptionZoomAccountId, zoomAccount, StringComparison.Ordinal)
            ? Allow(ByException)
            : Refuse(WorkMicrosoftNeedsApproval, ConnectRequestKind.WorkMicrosoftException);
    }

    /// <summary>True when the Zoom account has a sign-in method other than Microsoft
    /// or SSO: a way into Zoom as this user that doesn't pass their Microsoft sign-in.
    /// Checked at connection, and again whenever the panel is signed in.</summary>
    public static bool HasOtherSignIn(ZoomUser user) =>
        user.LoginTypes.Any(t => t is not MicrosoftOAuth and not SingleSignOn);

    private static bool EmailMatches(ZoomUser user, ClinicianSignin signin)
    {
        var zoomEmail = user.Email?.Trim();
        return !string.IsNullOrEmpty(zoomEmail)
            && signin.Emails.Any(e => !string.IsNullOrWhiteSpace(e)
                && string.Equals(e.Trim(), zoomEmail, StringComparison.OrdinalIgnoreCase));
    }

    private static ZoomAccountDecision Allow(string by) => new(true, null, null, by);

    private static ZoomAccountDecision Refuse(string why, ConnectRequestKind? request = null) => new(false, why, request);
}
