// Worker start / stop / restart buttons on the Live page (Owner and Admin only; the server checks the permission again).
(() => {
    'use strict';
    const root = document.getElementById('workerCtl');
    if (!root) return;
    const dot = document.getElementById('wkDot');
    const text = document.getElementById('wkText');
    const btns = [...root.querySelectorAll('[data-wk]')];
    const drop = document.getElementById('wkDrop');
    const toggle = document.getElementById('wkToggle');
    let busyUntil = 0;

    function setOpen(open) { drop.classList.toggle('open', open); toggle.setAttribute('aria-expanded', String(open)); }
    toggle.addEventListener('click', ev => { ev.stopPropagation(); setOpen(!drop.classList.contains('open')); });
    document.addEventListener('click', ev => { if (!ev.target.closest('#wkDrop')) setOpen(false); });
    document.addEventListener('keydown', ev => { if (ev.key === 'Escape') setOpen(false); });

    const warn = {
        start: 'Start the Worker?',
        stop: 'Stop the Worker?\n\nWhile it is stopped nothing watches open trades (stop-loss and exits do NOT run) and no new signals are taken.',
        restart: 'Restart the Worker?\n\nIt is down for about 10-20 seconds. Open trades are restored from the database afterwards.'
    };

    function show(state, note) {
        const kind = { running: 'live', stopped: 'offline', starting: 'connecting', stopping: 'connecting' }[state.code] || 'offline';
        dot.className = 'status-dot status-' + kind;
        text.textContent = note || (state.error ? ('Worker: ' + state.error) : ('Worker: ' + state.text));
        text.title = state.error || '';
        if (state.error) dot.className = 'status-dot status-offline';
        const waiting = Date.now() < busyUntil;
        for (const b of btns) {
            const a = b.dataset.wk;
            b.disabled = waiting || (a === 'start' ? !state.canStart : !state.canStop);
        }
        toggle.disabled = btns.every(b => b.disabled);
    }

    async function poll() {
        try {
            const r = await fetch(root.dataset.statusUrl, { credentials: 'same-origin', cache: 'no-store' });
            if (!r.ok) throw new Error(r.status);
            show(await r.json());
        } catch {
            show({ code: 'unknown', text: 'status unavailable', canStart: false, canStop: false });
        }
    }

    root.addEventListener('click', async ev => {
        const b = ev.target.closest('[data-wk]');
        if (!b || b.disabled) return;
        const action = b.dataset.wk;
        setOpen(false);
        if (!confirm(warn[action])) return;
        btns.forEach(x => { x.disabled = true; });
        try {
            const r = await fetch(root.dataset.actionUrl + '?action=' + encodeURIComponent(action), {
                method: 'POST', credentials: 'same-origin', headers: { 'X-CT-Action': '1' }
            });
            const j = await r.json().catch(() => ({}));
            if (!r.ok) { alert(j.message || 'Request failed.'); }
            else busyUntil = Date.now() + 4000;   // let the service change state before the buttons come back
        } catch {
            alert('Dashboard could not reach the server.');
        }
        poll();
    });

    poll();
    setInterval(poll, 4000);
})();