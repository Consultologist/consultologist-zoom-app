# consultologist-zoom-app

The **Zoom satellite** for Consultologist — a Zoom *General app* that lets a
clinician, from inside a Zoom meeting, turn the meeting's transcript into a
Consultologist consult and see the consults for that meeting. It is a
**delegated-token satellite** over the engine's existing doors
(`docs/SATELLITE_CALLERS.md` in the engine repo): it calls the engine **as the
signed-in clinician**, opens no new engine surface, and depends only on the
`transcript` input origin kind (engine #671, `provenance@v2026.09.6`).

Two legs (`docs/ZOOM_SATELLITE_SPIKE.md`):

- **Leg 1 — documents in the meeting.** The in-client panel lists the clinician's
  consults for the current meeting.
- **Leg 2 — the transcript as an input.** The app fetches the meeting's
  speaker-labeled cloud transcript from Zoom and submits it to the engine as a
  transcript. **Zoom does the transcription** (the clinic's paid feature); we run
  no speech-to-text.

## Architecture — backend-mediated

The ASP.NET Core backend holds both tokens and does all engine work
server-side; the browser panel is a thin [Zoom Apps SDK](https://developers.zoom.us/docs/zoom-apps/)
UI that talks only to this backend. Transcript bytes and tokens never reach the
browser.

- **Microsoft Entra** signs the clinician in (`Microsoft.Identity.Web`, auth-code
  flow) and yields a delegated `access_as_user` token for the engine — no
  On-Behalf-Of needed; #610 refuses app-only tokens, so it is always the
  clinician's token.
- **Zoom user-OAuth** (`cloud_recording:read`) lets the backend read the meeting's
  transcript.

The **verifiability boundary**: the app only fetches a transcript and submits
bytes. Extraction, canonicalisation, the effective-input hash and provenance are
computed by the **engine** at job start — the app never supplies them.

## Layout

```
src/Consultologist.ZoomApp.Core/   SDK-free, unit-tested core
  Engine/    EngineApiClient, EngineDtos, ConsultInputValue   (reused from the engine satellite pattern)
  Transcript/ VttToText (WEBVTT → plain text), TranscriptSubmission (the request builder)
  Meetings/  MeetingJobMap (meeting → job ids, per clinician)
src/Consultologist.ZoomApp/        ASP.NET Core host
  Program.cs   Entra + Zoom wiring; the panel-facing endpoints
  Zoom/        ZoomClient (OAuth + transcript fetch), ZoomAppContext (X-Zoom-App-Context), token store
  wwwroot/     the Zoom Apps SDK panel (index.html + app.js)
tests/Consultologist.ZoomApp.Tests/  xUnit, .Core only
```

Everything verifiable about the scaffold lives in `.Core`; the host is the Zoom /
Entra plumbing around it.

## Build, test, run locally

```bash
dotnet build
dotnet test
cp src/Consultologist.ZoomApp/appsettings.Development.json.sample \
   src/Consultologist.ZoomApp/appsettings.Development.json   # then fill it in (git-ignored)
dotnet run --project src/Consultologist.ZoomApp
```

The Home URL and the Zoom OAuth redirect must be **public HTTPS**, so front the
local app with a tunnel (`devtunnel host -p 5001` or ngrok) and use that host in
the Zoom app config and `Zoom:RedirectUri`.

## Operator runbook (deferred — not done by the scaffold)

### 1. Zoom General app (Marketplace → Develop → Build App → General app)
- **OAuth:** user-managed; scopes `cloud_recording:read` and `user:read` (the
  latter reads the connected account's email and sign-in method); redirect URL
  `https://<host>/zoom/callback`.
- **Home URL** `https://<host>/` (in-client panel). Add the panel's **capabilities**
  (`getRunningContext`, `getMeetingContext`, `getMeetingUUID`, `getUserContext`,
  `openUrl`; the last opens the web app for a workflow the panel can't fill).
- **Domain Allow List:** the satellite's own web origin (`https://<host>`),
  `login.microsoftonline.com` (Entra sign-in), and `app.consultologist.ai` (the web
  app the panel links to through `openUrl`). The engine host is **not** needed —
  the app is backend-mediated, so the browser only ever calls the satellite, never
  the engine directly. The Zoom Apps SDK is served from the app itself (`wwwroot/vendor`): Zoom refuses
  `cdn.jsdelivr.net` because it serves user-generated content. This mirrors the CSP
  the app serves (`CspOptions`).
- The app's **client secret** is also the key for the encrypted `X-Zoom-App-Context`
  header (`ZoomAppContext`, AES-256-GCM, key = SHA-256(secret)). Verify decryption
  against a live launch here.

### 2. Entra app registration (for calling the engine as the clinician)
- A confidential web app: redirect `https://<host>/signin-oidc`, the same sign-in
  audience as the engine API. This is the app's **own** Entra identity used only to
  sign the clinician in and request the engine scope.
- No client secret: a federated credential on the registration (issuer
  `https://login.microsoftonline.com/<tenant>/v2.0`, subject = the App Service's
  user-assigned identity's object id, audience `api://AzureADTokenExchange`), and the
  `AzureAd:ClientCredentials` settings below.

### 3. Admit the app to the engine (engine `docs/SATELLITE_CALLERS.md` §2)
- `az ad sp create --id <entra-app-id>`; a tenant-wide `oauth2PermissionGrant` of
  `access_as_user` on the engine API; **append** the app to the engine API's
  `api.preAuthorizedApplications` (read-modify-write — never replace).
- **CORS:** none needed. This is a backend-mediated (server-to-server) caller, not a
  browser origin fetching the engine, so no `Cors__AllowedOrigins` change.

### 4. Deploy
Continuous deploy is `.github/workflows/deploy.yml` (GitHub → Azure OIDC, no
secrets) to App Service `consultologist-zoom-app`. Set the repo vars
`AZURE_CLIENT_ID` / `AZURE_TENANT_ID` / `AZURE_SUBSCRIPTION_ID` and the `deploy`
environment, and put the real `AzureAd` / `Zoom` / `Engine` settings in App Service
configuration. The runtime is .NET 10 (App Service no longer offers .NET 8, whose
support ended in November 2026).

## Which workflows the app runs

The app fills one input, the transcript slot, and renders no other. Before it fetches
a transcript it reads the pinned package (`GET WorkflowPackages/Current`, the
satellites' only contract, which changes by addition only) and starts the job when
the package declares the slot and no other **required** input; at specVersion 31 the
slot must also be on no channel or the `transcript` channel. Optional inputs stay
unset, which the engine reads as `null` (at 31 that is how an optional boolean, the
old per-run macro choice, keeps its default); macros are never offered, and a 31
package sends none. Any other package starts nothing, and the panel shows
*"This workflow needs the web app"* with a link to https://app.consultologist.ai.
If the package can't be read, the job starts as before and the engine judges it.
Works with packages at specVersion 30 and 31 alike (`PackageFit`).

## Which Zoom accounts can connect

At connect, the app asks Zoom who the account is (`GET users/me`: its email,
how it signs in, and which Zoom account it belongs to) and keeps the token only
when the account fits the clinician's Consultologist sign-in
(`ZoomAccountGate`):

| Consultologist sign-in | Zoom account it may connect |
|---|---|
| Personal Microsoft account | Signs in with **Microsoft** (`login_types` 27) |
| Organisational account | Signs in with **single sign-on** (101) and belongs to the Zoom account the operator **paired** with the organisation (its Entra tenant) |
| Organisational account, approved exception | Signs in with **Microsoft** (27) and is the Zoom account the operator **approved** for that clinician (for clinics without Zoom SSO) |

In every case the Zoom account's email must be one of the addresses on the
clinician's sign-in (the `email`, `preferred_username` and `upn` claims),
compared without regard to case. Google, Apple, Facebook and
email-and-password Zoom accounts are always refused, and so is an account that
has Microsoft or SSO sign-in **plus** any other way in (a Zoom password, Google,
...). The Zoom panel trusts Zoom's sign-in, so every way into the Zoom account must
pass the clinician's Microsoft sign-in. This is checked at connect and again at
every panel sign-in.

Any refusal keeps nothing. When an approval could fix it (an organisation not
yet paired, or a work Microsoft account needing an exception), the app records a
**request** and the page shows a reference for the clinician to quote to
support (`Support:Email`).

### Approving requests

The operator runs the app's command line on their own machine, signed in with
`az` (*Storage Table Data Contributor* on the app's storage). The app has no web
endpoint for this.

```bash
dotnet run --project src/Consultologist.ZoomApp -- operator --table-uri https://<account>.table.core.windows.net list
dotnet run --project src/Consultologist.ZoomApp -- operator --table-uri … approve <reference>
dotnet run --project src/Consultologist.ZoomApp -- operator --table-uri … reject <reference>
dotnet run --project src/Consultologist.ZoomApp -- operator --table-uri … withdraw <reference>
```

- `approve` records the pairing or the exception; the clinician then connects again.
- Re-pairing an organisation with another Zoom account deletes the Zoom tokens the old pairing allowed.
- `withdraw` removes an approval (by the reference it was approved from) and
  deletes the stored Zoom tokens it allowed, so the change takes effect at once.

## Generate when ready

Zoom makes a meeting's cloud-recording **audio transcript** only after the recording is processed, usually after the meeting ends, when the panel no longer has the meeting. So **Generate** pressed in the meeting:
- **starts the consult at once** if the transcript already exists;
- **otherwise records a pending request** (202), and the panel says the consult starts by itself when the transcript is ready.

A background poller (`GenerateWhenReady`) checks the waiting requests every `Generation:PollSeconds`, with each clinician's own Zoom token. When the transcript exists, it starts the consult as the clinician: the same checks as Generate, then the meeting-to-job record. A request that can't start says why: sign in again (the engine token is gone, #16), Zoom not connected, or the workflow needs the web app. A request expires after `Generation:ExpiryHours`. Requests are kept in the table `ZoomPendingGenerations`, encrypted like `ZoomTokens`, with no transcript or consult text.

Only the audio transcript is used (`TRANSCRIPT` / `audio_transcript`), never the closed-caption VTT, which holds the live captions. Zoom's "transcript completed" webhook would be faster, but it needs a Business licence, so the app polls (#18).

## How the panel looks

The panel opens on a single **Sign in** screen and shows the meeting view (Generate, the meeting's consults) only once signed in. Outside Zoom it says to open the app inside Zoom.

The panel and the app's own browser pages share one stylesheet (`wwwroot/app.css`). Its colours follow the viewer's setting, light or dark (system/auto, through `prefers-color-scheme`), with WCAG AA contrast in both. There are no inline styles, so the CSP's `style-src` is `'self'` alone.

## How the panel signs in

Microsoft's sign-in page refuses to be shown inside another page (`X-Frame-Options: DENY`), and Zoom's panel is one. So the panel never signs in by itself; the clinician's normal browser does it:

1. The panel's first `/api` call answers **401**. Inside Zoom, the panel shows **Sign in**, which opens `/zoom/panel-signin` in the normal browser (`zoomSdk.openUrl`). "Connect your Zoom account" does the same.
2. `/zoom/panel-signin` (in the browser):
   - signs the clinician in with Microsoft;
   - connects Zoom first if there's no approved connection (then comes back);
   - signs the browser in again if the engine token is gone (the cache is in memory, #16).

   It then records **this Zoom user → this clinician** (table `ZoomPanelSignins`, encrypted like `ZoomTokens`) and sends the browser back to Zoom by a deep link (`POST zoomapp/deeplink`).
3. Zoom reopens the panel. Its encrypted `X-Zoom-App-Context` names the Zoom user (`uid`). Every open re-decides the panel's sign-in:
   - signed in as that Zoom user's linked clinician, while their Zoom connection stands;
   - otherwise signed out, so switching Zoom accounts on one device never keeps the previous user's sign-in. A withdrawn connection also forgets the link.

   **The sign-in travels in the page, not a cookie** (#25): Zoom's panel browser doesn't keep the app's cookies (#20). On a signed-in open, the Home-URL page carries a **panel token** in `<meta name="consultologist-panel">`. It's encrypted with Data Protection, bound to the Zoom user, carries the meeting Zoom verified, and is honoured for at most 12 hours and never past the link's 36. The page isn't cached. The panel sends the token on every `/api` call (`X-Consultologist-Panel`). The app honours it while the link stands (the Zoom connection, the 36 hours), signs the call in as the linked clinician, and takes the call's verified meeting from it. A token that isn't honoured answers 401 (`panel-sign-in-ended`), and the panel offers Sign in.

The trust is the Zoom account's: whoever is signed in to Zoom as a linked Zoom user, on any device, gets that clinician's panel. Three things bound it:
- **The email:** the Zoom account's email must match the clinician's.
- **Microsoft or SSO only:** the Zoom account signs in only through Microsoft or SSO (see "Which Zoom accounts can connect"), so getting into Zoom as that user means passing their Microsoft sign-in.
- **A 36-hour lifetime:** a panel sign-in lasts 36 hours from the browser sign-in that made it, counted from then and not from each open. After that, Sign in goes through the browser again, where the organisation's Microsoft policies apply afresh.
- **Microsoft is asked at every open:** before the panel is signed in, the app redeems the clinician's refresh token at Microsoft, bypassing the cached engine token. A disabled account, revoked sessions or a reset password therefore sign the panel out at the next open, not when the cached token runs out (up to an hour).

What the app can't check at an open: rules that need the clinician's own device or location (compliant devices, trusted locations, MFA again). The panel's Microsoft calls come from the app's server, not the clinician's device. Those rules apply at the browser sign-in, at least every 36 hours.

**For clinics' Zoom admins.** The panel trusts Zoom's sign-in, so how long Zoom stays signed in matters too. A Zoom admin can make Zoom ask for the SSO sign-in again more often (Zoom's sign-in session or timeout settings for the account; see Zoom's admin documentation for the current names). Your Microsoft policies then apply each time Zoom signs in again.

A successful Zoom connection records the link too, so after the first time the panel signs in silently when Zoom opens it. If the deep link fails, the browser page says to reopen the app in Zoom, which has the same effect.

## Configuration

| Key | Meaning |
|---|---|
| `Engine:ApiHost` | The engine API base, e.g. `https://east.ca.api.consultologist.ai/api`. |
| `Engine:AccessAsUserScope` | `api://b3866040-…/access_as_user` — the engine scope the app requests. |
| `Engine:TranscriptInputSlot` | The declared input slot the transcript rides (stamped `transcript`). See *Which workflows the app runs*. |
| `AzureAd:*` | The app's Entra registration (tenant, client id, callback). Deployed, it signs in with no secret: `AzureAd:ClientCredentials:0:SourceType` = `SignedAssertionFromManagedIdentity` and `…:ManagedIdentityClientId` = the App Service's user-assigned identity, which a federated credential on the registration trusts. Locally, `AzureAd:ClientSecret` in the git-ignored development file. |
| `AZURE_CLIENT_ID` | The user-assigned identity's client id, so `DefaultAzureCredential` (the table stores) picks it. |
| `Storage:TableServiceUri` | The table endpoint for the durable stores (identity-only; *Storage Table Data Contributor* for the identity). Unset = in-memory stores. |
| `Zoom:ClientId` / `ClientSecret` | The Zoom General app's OAuth credentials. |
| `Zoom:RedirectUri` | `https://<host>/zoom/callback`. |
| `Zoom:Scopes` | `cloud_recording:read` and `user:read`. |
| `Support:Email` | The address a refused clinician is told to email with their reference. Unset = "contact Consultologist support". |
| `Generation:PollSeconds` | How often waiting Generate requests are checked for Zoom's transcript. Default 120. |
| `Generation:ExpiryHours` | How long a Generate request waits for the transcript before it expires. Default 24. |

Secrets live in the git-ignored `appsettings.Development.json` (local) or App
Service settings (deployed); the checked-in `appsettings.json` carries placeholders.

## License

PolyForm Strict 1.0.0 — see `LICENSE.md`.
