// Upstox daily token widget + "token needed" popup. Loaded globally (see _Layout.cshtml), so it works on every page.
//
// Flow:
//   1. On every page load (and every 60 s) GET /api/token/status from the Worker. The Worker asks Upstox whether the
//      token is really accepted, so state is one of: ok | missing | expired | unknown.
//   2. missing / expired  ->  a popup opens with a "Generate Token" button (the sidebar widget shows the same button).
//   3. The button opens /auth/upstox/authorize in a NEW TAB (login/OTP happens on Upstox's own page).
//   4. The Worker saves the token and restarts itself, announcing it over SignalR ("TokenGenerated", restarting: true).
//      The popup then shows "Restarting Worker..." and waits until the Worker is back (new startedAt, token ok),
//      then closes by itself.
(function () {
    'use strict';

    const widget = document.getElementById('tokenWidget');
    if (!widget) return;

    const statusUrl = widget.dataset.statusUrl;
    const authorizeUrl = widget.dataset.authorizeUrl;
    const hubUrl = widget.dataset.hubUrl;

    let current = 'checking';
    let startedAtBefore = null;     // Worker start time seen before the restart
    let restarting = false;
    let waitingLogin = false;
    let dismissed = false;          // popup closed with "Later" -> stays closed until the page is reloaded
    let restartDeadline = 0;
    let lastStartedAt = null;

    // ---------------- popup ----------------
    const overlay = document.createElement('div');
    overlay.className = 'tk-overlay';
    overlay.hidden = true;
    overlay.innerHTML =
        '<div class="tk-modal" role="dialog" aria-modal="true" aria-labelledby="tkTitle">' +
        '<h2 id="tkTitle" class="tk-title"></h2>' +
        '<p id="tkText" class="tk-text"></p>' +
        '<div class="tk-actions">' +
        '<button type="button" class="ct-btn tk-later" id="tkLater">Later</button>' +
        '<button type="button" class="ct-btn tk-go" id="tkGo">Generate Token</button>' +
        '</div></div>';
    document.body.appendChild(overlay);
    const elTitle = overlay.querySelector('#tkTitle');
    const elText = overlay.querySelector('#tkText');
    const btnGo = overlay.querySelector('#tkGo');
    const btnLater = overlay.querySelector('#tkLater');

    function showPopup(title, text, opts) {
        opts = opts || {};
        elTitle.textContent = title;
        elText.textContent = text;
        btnGo.hidden = !opts.go;
        btnGo.disabled = false;
        btnGo.textContent = opts.goText || 'Generate Token';
        btnLater.hidden = !opts.later;
        overlay.classList.toggle('tk-busy', !!opts.busy);
        overlay.hidden = false;
    }
    function hidePopup() { overlay.hidden = true; }

    function generate() {
        waitingLogin = true;
        window.open(authorizeUrl, '_blank', 'noopener');
        showPopup('Waiting for Upstox login',
            'Complete the login / OTP in the new tab. This window updates by itself once the token is generated and the Worker has restarted.',
            { go: true, goText: 'Open login again', later: true, busy: true });
    }
    btnGo.addEventListener('click', generate);
    btnLater.addEventListener('click', () => { dismissed = true; hidePopup(); });

    function popupFor(state) {
        if (restarting || dismissed) return;
        if (state === 'expired') {
            showPopup('Upstox token expired', 'Upstox no longer accepts today’s token. Generate a new one to continue — the Worker restarts automatically afterwards.', { go: true, later: true });
        } else if (state === 'missing') {
            showPopup('Upstox token needed', 'No token has been generated for today yet. Generate it to start live tracking — the Worker restarts automatically afterwards.', { go: true, later: true });
        } else if (!waitingLogin) {
            hidePopup();
        }
    }

    // ---------------- sidebar widget ----------------
    function render(state, extra) {
        current = state;
        window.ctToken = { state: state === 'ok' ? 'generated' : state, at: extra || null };
        window.dispatchEvent(new CustomEvent('ct:token', { detail: window.ctToken }));
        if (state === 'checking') {
            widget.innerHTML = '<span class="ct-sub">Checking token...</span>';
        } else if (state === 'ok') {
            const time = extra ? new Date(extra).toLocaleTimeString('en-IN', { hour: '2-digit', minute: '2-digit' }) : '';
            widget.innerHTML =
                `<span class="token-pill token-pill-ok" title="Upstox accepts today's token">` +
                `Token OK${time ? ' • ' + time : ''}</span>`;
        } else if (state === 'missing' || state === 'expired') {
            widget.innerHTML =
                `<span class="token-pill token-pill-missing">${state === 'expired' ? 'Token expired' : 'Token missing for today'}</span>` +
                '<button type="button" class="ct-btn" id="generateTokenBtn">Generate Token</button>';
            document.getElementById('generateTokenBtn').addEventListener('click', generate);
        } else {
            widget.innerHTML = '<span class="ct-sub" style="color:var(--loss-ink)" title="Worker Service unreachable">Token status unknown</span>';
        }
    }

    // ---------------- status ----------------
    async function fetchStatus() {
        const res = await fetch(statusUrl, { headers: { Accept: 'application/json' }, cache: 'no-store' });
        if (!res.ok) throw new Error('bad status');
        return res.json();
    }

    function stateOf(d) {
        // older Workers only send "generated"
        return d.state || (d.generated ? 'ok' : 'missing');
    }

    async function checkStatus() {
        try {
            const d = await fetchStatus();
            const state = stateOf(d);
            lastStartedAt = d.startedAt || lastStartedAt;
            if (restarting) return;   // the restart watcher owns the UI meanwhile
            const changed = state !== current;
            render(state === 'unknown' ? 'error' : state, d.generatedAt);
            if (state === 'missing' || state === 'expired') { if (changed || overlay.hidden) popupFor(state); }
            else if (state === 'ok') { waitingLogin = false; hidePopup(); }
        } catch {
            if (!restarting) render('error');
        }
    }

    // After "TokenGenerated, restarting": wait until the Worker is back (new start time + token ok).
    function watchRestart() {
        restarting = true;
        restartDeadline = Date.now() + 120000;
        showPopup('Token generated', 'Restarting the Worker so everything starts with the new token…', { busy: true });
        const timer = setInterval(async () => {
            if (Date.now() > restartDeadline) {
                clearInterval(timer);
                restarting = false;
                showPopup('Worker did not come back', 'The token is saved, but the Worker has not restarted by itself. Start the Worker manually.', { later: true });
                dismissed = false;
                return;
            }
            try {
                const d = await fetchStatus();
                const back = !startedAtBefore || (d.startedAt && d.startedAt !== startedAtBefore);
                if (back && stateOf(d) === 'ok') {
                    clearInterval(timer);
                    restarting = false;
                    waitingLogin = false;
                    render('ok', d.generatedAt);
                    showPopup('All set', 'Token OK and the Worker is running again.', { later: true });
                    overlay.querySelector('#tkLater').textContent = 'Close';
                    setTimeout(() => { hidePopup(); btnLater.textContent = 'Later'; }, 2500);
                }
            } catch { /* Worker is down while restarting -- keep waiting */ }
        }, 2000);
    }

    render('checking');
    checkStatus();

    if (window.signalR) {
        const connection = new signalR.HubConnectionBuilder()
            .withUrl(hubUrl)
            .withAutomaticReconnect([0, 2000, 5000, 10000, 30000])
            .build();

        connection.on('TokenGenerated', d => {
            if (d && d.restarting) { startedAtBefore = lastStartedAt; watchRestart(); }
            else { waitingLogin = false; render('ok', d && d.generatedAt); hidePopup(); }
        });
        connection.onreconnected(checkStatus);
        connection.start().catch(() => { /* status still shown from the fetches */ });
    }

    // Safety net in case the SignalR event is missed (hub momentarily down, login finished in another tab).
    setInterval(checkStatus, 60000);
})();