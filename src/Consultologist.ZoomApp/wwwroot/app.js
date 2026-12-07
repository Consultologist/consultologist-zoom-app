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

async function openPanelSignin() {
  await zoomSdk.openUrl({ url: new URL(PANEL_SIGNIN, location.origin).href });
  setStatus('Finish signing in in your browser. Zoom brings you back here; if it doesn\'t, close and reopen this app.');
}

// Why the app refused the call: which check failed, no personal detail.
const REASONS = {
  'not-signed-in': 'not signed in',
  'different-zoom-user': 'signed in for a different Zoom user',
  'sign-in-again': 'the sign-in needs renewing',
};

function showSignIn(reason) {
  if (typeof zoomSdk === 'undefined') {
    // Outside Zoom (a normal browser): sign in here.
    location.href = '/signin';
    return;
  }
  const status = $('status');
  status.textContent = 'Sign in to Consultologist to use this app. ';
  const button = document.createElement('button');
  button.textContent = 'Sign in';
  button.addEventListener('click', () => openPanelSignin().catch((e) => setStatus(`Could not open the browser: ${e.message}`)));
  status.appendChild(button);
  if (reason) {
    const why = document.createElement('p');
    why.className = 'muted';
    why.textContent = `(${REASONS[reason] ?? reason})`;
    status.appendChild(why);
  }
}

async function api(path, options) {
  const res = await fetch(path, { credentials: 'same-origin', ...options });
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
    if (typeof zoomSdk === 'undefined') return;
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
    if (res.status === 404) { setStatus('No transcript found for this meeting yet.'); return; }
    if (res.status === 422) { showNeedsWebApp(await res.json()); return; }
    if (!res.ok) { setStatus(`Could not start: ${res.status}`); return; }
    const { jobId } = await res.json();
    await pollJob(jobId);
  } finally {
    $('generate').disabled = false;
  }
}

async function main() {
  if (typeof zoomSdk === 'undefined') {
    $('meeting').textContent = 'Open this inside Zoom to use it.';
    return;
  }
  try {
    await zoomSdk.config({
      capabilities: ['getRunningContext', 'getMeetingContext', 'getMeetingUUID', 'getUserContext', 'openUrl'],
    });
    const ctx = await zoomSdk.getRunningContext();
    if (ctx.context === 'inMeeting') {
      const { meetingUUID } = await zoomSdk.getMeetingUUID();
      meetingUuid = meetingUUID;
      // Prefer the server-verified meeting (from the signed X-Zoom-App-Context)
      // over the browser value when the backend has one.
      try {
        const c = await api('/api/meeting/context');
        if (c.ok) {
          const verified = await c.json();
          if (verified.meetingId) meetingUuid = verified.meetingId;
        }
      } catch { /* fall back to the SDK value */ }
      $('meeting').textContent = 'In meeting.';
      $('generate').disabled = false;
      await loadConsults();
    } else {
      $('meeting').textContent = 'Open the app during a meeting to use its transcript.';
    }
  } catch (e) {
    if (e.message === SIGN_IN_NEEDED) return; // the Sign in button is showing
    $('meeting').textContent = `Zoom context unavailable: ${e.message}`;
  }
}

// Inside Zoom, "connect your Zoom account" goes through the browser too.
$('connect').addEventListener('click', (e) => {
  if (typeof zoomSdk === 'undefined') return;
  e.preventDefault();
  openPanelSignin().catch((err) => setStatus(`Could not open the browser: ${err.message}`));
});

$('generate').addEventListener('click', generate);
main();
