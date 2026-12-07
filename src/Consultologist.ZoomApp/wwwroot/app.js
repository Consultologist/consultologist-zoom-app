// The Zoom panel. It resolves the meeting from the Zoom Apps SDK and drives the
// two legs through this app's own backend: list the meeting's consults (Leg 1)
// and generate one from the meeting transcript (Leg 2). No engine calls, no
// tokens here — the backend holds the clinician's Entra and Zoom tokens.
// A module (strict by default): the SDK is imported from this app's own origin.
import zoomSdk from '/vendor/zoom-appssdk/0.16.0/sdk.es.js';

const $ = (id) => document.getElementById(id);
const setStatus = (msg) => { $('status').textContent = msg; };

let meetingUuid = null;

// Microsoft's sign-in page refuses to be shown inside Zoom's panel, so the panel
// signs in through the clinician's normal browser: /zoom/panel-signin signs them in
// there (connecting Zoom first if needed) and sends them back to Zoom, which
// reopens this panel signed in. The same page connects Zoom.
const PANEL_SIGNIN = '/zoom/panel-signin';
const SIGN_IN_NEEDED = 'sign-in needed';

// One view at a time: signed out (only the sign-in) or signed in (the meeting).
function show(view) {
  $('loading').hidden = true;
  $('signed-out').hidden = view !== 'signed-out';
  $('signed-in').hidden = view !== 'signed-in';
}

async function openPanelSignin(statusId) {
  await zoomSdk.openUrl({ url: new URL(PANEL_SIGNIN, location.origin).href });
  $(statusId).textContent = 'Finish signing in in your browser. Zoom brings you back here; if it doesn\'t, close and reopen this app.';
}

// Why the app refused the call: which check failed, no personal detail.
const REASONS = {
  'not-signed-in': 'not signed in',
  'different-zoom-user': 'signed in for a different Zoom user',
  'sign-in-again': 'the sign-in needs renewing',
  'panel-sign-in-ended': 'the panel sign-in has ended',
};

function showSignIn(reason) {
  show('signed-out');
  $('reason').textContent = reason ? `(${REASONS[reason] ?? reason})` : '';
}

// The panel's sign-in, put in the page by the server on a signed-in open (#25):
// Zoom's panel browser doesn't keep the app's cookies, so every call carries it.
const PANEL_TOKEN = document.querySelector('meta[name="consultologist-panel"]')?.content ?? null;

async function api(path, options = {}) {
  const headers = new Headers(options.headers);
  if (PANEL_TOKEN) headers.set('X-Consultologist-Panel', PANEL_TOKEN);
  const res = await fetch(path, { credentials: 'same-origin', ...options, headers });
  if (res.status === 401) {
    showSignIn(res.headers.get('X-Consultologist-Reason'));
    throw new Error(SIGN_IN_NEEDED);
  }
  return res;
}

async function loadConsults() {
  if (!meetingUuid) return;
  const res = await api(`/api/meeting/${encodeURIComponent(meetingUuid)}/consults`);
  if (!res.ok) return;
  const jobs = await res.json();
  const ul = $('consults');
  ul.innerHTML = '';
  if (!jobs.length) { ul.innerHTML = '<li class="muted">None yet.</li>'; return; }
  for (const j of jobs) {
    const li = document.createElement('li');
    li.textContent = `${j.status} · ${j.jobId.slice(0, 8)}… · ${new Date(j.createdAtUtc).toLocaleString()}`;
    ul.appendChild(li);
  }
}

// Where a Generate pressed before Zoom's transcript existed stands (#18).
const PENDING_REASONS = {
  'sign-in-again': 'sign in again, then press Generate',
  'zoom-not-connected': 'connect your Zoom account, then press Generate',
  'needs-web-app': 'this workflow needs the web app',
};

async function loadPending() {
  if (!meetingUuid) return;
  const res = await api(`/api/meeting/${encodeURIComponent(meetingUuid)}/pending`);
  const line = $('pending');
  if (res.status !== 200) { line.textContent = ''; return; }
  const p = await res.json();
  const at = new Date(p.requestedAtUtc).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
  line.textContent = {
    waiting: `Waiting for Zoom's transcript (requested ${at}). The consult starts by itself when it's ready, usually a few minutes after the meeting ends; you can close this panel.`,
    started: '',
    failed: `Couldn't start the consult: ${PENDING_REASONS[p.reason] ?? p.reason}.`,
    expired: `Zoom's transcript didn't arrive within a day of the request (${at}). Press Generate to try again.`,
  }[p.status] ?? '';
}

async function pollJob(jobId) {
  for (;;) {
    const res = await api(`/api/jobs/${encodeURIComponent(jobId)}`);
    const job = await res.json();
    if (['Completed', 'Failed', 'Cancelled'].includes(job.status)) {
      setStatus(job.status === 'Completed'
        ? `Done. Effective-input hash: ${job.effectiveInputHash ?? '—'}`
        : `Ended: ${job.status}`);
      await loadConsults();
      return;
    }
    setStatus(`Working… (${job.status})`);
    await new Promise((r) => setTimeout(r, 3000));
  }
}

// The pinned workflow has an input this panel can't fill: say so, and link the
// web app. Inside Zoom the link opens in the browser through the SDK when the
// openUrl capability is granted; otherwise it is an ordinary link.
function showNeedsWebApp({ message, link }) {
  const status = $('status');
  status.textContent = '';
  const a = document.createElement('a');
  a.href = link;
  a.textContent = message;
  a.target = '_blank';
  a.rel = 'noopener noreferrer';
  a.addEventListener('click', async (e) => {
    e.preventDefault();
    try { await zoomSdk.openUrl({ url: link }); } catch { window.open(link, '_blank', 'noopener'); }
  });
  status.appendChild(a);
}

async function generate() {
  if (!meetingUuid) return;
  $('generate').disabled = true;
  setStatus('Fetching the transcript and starting the consult…');
  try {
    const res = await api(`/api/meeting/${encodeURIComponent(meetingUuid)}/generate`, { method: 'POST' });
    if (res.status === 409) { setStatus('Connect your Zoom account first.'); return; }
    if (res.status === 202) {
      // Zoom makes the transcript after the recording is processed, usually after
      // the meeting ends; the app starts the consult then, without this panel.
      setStatus('');
      await loadPending();
      return;
    }
    if (res.status === 422) { showNeedsWebApp(await res.json()); return; }
    if (!res.ok) { setStatus(`Could not start: ${res.status}`); return; }
    const { jobId } = await res.json();
    await pollJob(jobId);
  } finally {
    $('generate').disabled = false;
  }
}

async function main() {
  // Outside Zoom the SDK refuses to configure: say where the app works.
  try {
    await zoomSdk.config({
      capabilities: ['getRunningContext', 'getMeetingContext', 'getMeetingUUID', 'getUserContext', 'openUrl'],
    });
  } catch {
    show('signed-out');
    $('signed-out-message').textContent = 'Open this app inside Zoom to use it.';
    $('signin').hidden = true;
    return;
  }

  // Signed in first: the meeting view only once the app knows who this is. The
  // context call also gives the server-verified meeting (the signed
  // X-Zoom-App-Context), which the panel prefers over the browser value.
  let verifiedMeeting = null;
  try {
    const c = await api('/api/meeting/context');
    if (c.ok) verifiedMeeting = (await c.json()).meetingId ?? null;
  } catch (e) {
    if (e.message === SIGN_IN_NEEDED) return; // the sign-in view is showing
    showSignIn(null);
    $('signin-status').textContent = `Could not reach Consultologist: ${e.message}`;
    return;
  }

  show('signed-in');
  try {
    const ctx = await zoomSdk.getRunningContext();
    if (ctx.context === 'inMeeting') {
      const { meetingUUID } = await zoomSdk.getMeetingUUID();
      meetingUuid = verifiedMeeting ?? meetingUUID;
      $('meeting').textContent = 'In meeting.';
      $('generate').disabled = false;
      await loadConsults();
      await loadPending();
    } else {
      $('meeting').textContent = 'Open the app during a meeting to use its transcript.';
    }
  } catch (e) {
    if (e.message === SIGN_IN_NEEDED) return;
    $('meeting').textContent = `Zoom context unavailable: ${e.message}`;
  }
}

$('signin').addEventListener('click', () =>
  openPanelSignin('signin-status').catch((e) => { $('signin-status').textContent = `Could not open the browser: ${e.message}`; }));

// "Connect your Zoom account" goes through the browser too.
$('connect').addEventListener('click', (e) => {
  e.preventDefault();
  openPanelSignin('status').catch((err) => setStatus(`Could not open the browser: ${err.message}`));
});

$('generate').addEventListener('click', generate);
main();
