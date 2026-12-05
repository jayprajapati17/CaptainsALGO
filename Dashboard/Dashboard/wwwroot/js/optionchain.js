// Live page, "Option chain" tab: renders the Worker's "OptionChainChanged" snapshot (pushed once a second over the same SignalR
// connection live.js opens) as ATM +/- N strikes with Volume, OI, Delta and LTP per side. Cells are updated in place; an LTP that
// changes flashes green (up) or red (down) with an arrow, so the meaning does not depend on colour alone.
(function () {
    'use strict';

    const root = document.getElementById('liveRoot');
    if (!root) return;

    const chainUrl = root.dataset.chainUrl;
    const $ = (id) => document.getElementById(id);
    const panel = $('chainPanel'), positions = $('positionsPanel'), body = $('ocBody');
    const sidesSel = $('ocSides'), pauseBtn = $('ocPause'), pill = $('ocPill'), dot = $('ocDot'), statusEl = $('ocStatus');

    const int = new Intl.NumberFormat('en-IN', { maximumFractionDigits: 0 });
    const dec2 = new Intl.NumberFormat('en-IN', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
    const STALE_AFTER_SECONDS = 5;

    let latest = null;          // newest snapshot received
    let shown = null;           // snapshot currently on screen (differs from `latest` while paused)
    let paused = false;
    let receivedAt = 0;         // when `latest` arrived (client clock)
    let hubState = 'connecting';
    let sides = readSides();
    let rowKey = '';            // identifies the strikes drawn, so the body is rebuilt only when the window moves
    let cells = [];             // [{strike, ce:{vol,oi,delta,ltp}, pe:{...}, tr, strikeCell, prev:{ce,pe}}]

    // ---------------------------------------------------------------- tabs
    document.querySelectorAll('[data-live-tab]').forEach((tab) => {
        tab.addEventListener('click', (e) => {
            e.preventDefault();
            const chain = tab.dataset.liveTab === 'chain';
            panel.classList.toggle('d-none', !chain);
            positions.classList.toggle('d-none', chain);
            document.querySelectorAll('[data-live-tab]').forEach((t) => {
                const on = t === tab;
                t.classList.toggle('chip-active', on);
                t.setAttribute('aria-selected', on ? 'true' : 'false');
            });
            try { localStorage.setItem('liveTab', chain ? 'chain' : 'positions'); } catch { /* storage blocked: fine */ }
        });
    });

    function readSides() {
        try { const v = parseInt(localStorage.getItem('chainSides'), 10); if (v > 0) return v; } catch { /* ignore */ }
        return 0;   // 0 = use everything the Worker sends
    }

    // ---------------------------------------------------------------- strikes selector
    sidesSel.addEventListener('change', () => {
        sides = parseInt(sidesSel.value, 10) || 0;
        try { localStorage.setItem('chainSides', String(sides)); } catch { /* ignore */ }
        if (shown) render(shown);
    });

    function fillSidesOptions(maxSide) {
        if (sidesSel.dataset.max === String(maxSide)) return;
        sidesSel.dataset.max = String(maxSide);
        sidesSel.innerHTML = '';
        for (let n = 1; n <= maxSide; n++) {
            const o = document.createElement('option');
            o.value = String(n);
            o.textContent = String(n);
            sidesSel.appendChild(o);
        }
        if (!(sides > 0) || sides > maxSide) sides = maxSide;
        sidesSel.value = String(sides);
    }

    // ---------------------------------------------------------------- pause
    pauseBtn.addEventListener('click', () => {
        paused = !paused;
        pauseBtn.textContent = paused ? 'Resume' : 'Pause';
        if (!paused && latest) { shown = latest; render(shown); }
        updatePill();
    });

    // ---------------------------------------------------------------- rendering
    function td(cls) {
        const c = document.createElement('td');
        if (cls) c.className = cls;
        return c;
    }

    function buildBody(rows) {
        body.innerHTML = '';
        cells = rows.map((r) => {
            const tr = document.createElement('tr');
            const o = {
                strike: r.strike, tr,
                ce: { vol: td('num'), oi: td('num oc-oi oc-oi-ce'), delta: td('num'), ltp: td('num oc-ltp') },
                pe: { ltp: td('num oc-ltp'), delta: td('num'), oi: td('num oc-oi oc-oi-pe'), vol: td('num') },
                strikeCell: td('num oc-strike'),
                prev: { ce: null, pe: null }
            };
            tr.append(o.ce.vol, o.ce.oi, o.ce.delta, o.ce.ltp, o.strikeCell, o.pe.ltp, o.pe.delta, o.pe.oi, o.pe.vol);
            body.appendChild(tr);
            return o;
        });
    }

    function setText(el, text) { if (el.textContent !== text) el.textContent = text; }

    function flash(cell, dir, text) {
        cell.textContent = (dir > 0 ? '▲ ' : dir < 0 ? '▼ ' : '') + text;
        cell.classList.remove('oc-up', 'oc-down');
        if (dir === 0) return;
        void cell.offsetWidth;   // restart the animation
        cell.classList.add(dir > 0 ? 'oc-up' : 'oc-down');
    }

    function fillSide(c, side, prevLtp, isCall, strike, spot, maxOi) {
        const has = side.ltp > 0;
        setText(c.vol, has && side.volume > 0 ? int.format(side.volume) : '—');
        setText(c.oi, has && side.oi > 0 ? int.format(side.oi) : '—');
        c.oi.style.setProperty('--w', (maxOi > 0 ? Math.round((side.oi / maxOi) * 100) : 0) + '%');
        setText(c.delta, side.delta == null ? '—' : dec2.format(side.delta));
        const text = has ? dec2.format(side.ltp) : '—';
        const dir = has && prevLtp != null ? Math.sign(side.ltp - prevLtp) : 0;
        if (dir !== 0 || c.ltp.textContent === '') flash(c.ltp, dir, text);
        else if (c.ltp.textContent.replace(/^[▲▼] /, '') !== text) setText(c.ltp, text);
        const itm = isCall ? strike < spot : strike > spot;
        for (const k of ['vol', 'oi', 'delta', 'ltp']) c[k].classList.toggle('oc-itm', itm);
    }

    function render(snap) {
        const max = Math.floor(((snap.rows || []).length - 1) / 2);
        if (max > 0) fillSidesOptions(max);

        let rows = snap.rows || [];
        if (sides > 0 && rows.length > 0) {
            rows = rows.filter((r) => Math.abs(r.strike - snap.atm) <= sides * (snap.step || 50));
        }

        $('ocSpot').textContent = snap.spot > 0 ? dec2.format(snap.spot) : '—';
        $('ocExpiry').textContent = snap.expiry ? new Date(snap.expiry + 'T00:00:00').toLocaleDateString('en-IN', { day: '2-digit', month: 'short', year: 'numeric' }) : '—';
        $('ocAtm').textContent = snap.atm > 0 ? int.format(snap.atm) : '—';

        const key = rows.map((r) => r.strike).join(',');
        if (key !== rowKey) { rowKey = key; buildBody(rows); }

        const maxOi = rows.reduce((m, r) => Math.max(m, r.ce.oi, r.pe.oi), 0);
        let ceOi = 0, peOi = 0, ceVol = 0, peVol = 0;

        rows.forEach((r, i) => {
            const o = cells[i];
            fillSide(o.ce, r.ce, o.prev.ce, true, r.strike, snap.spot, maxOi);
            fillSide(o.pe, r.pe, o.prev.pe, false, r.strike, snap.spot, maxOi);
            o.prev.ce = r.ce.ltp > 0 ? r.ce.ltp : null;
            o.prev.pe = r.pe.ltp > 0 ? r.pe.ltp : null;
            setText(o.strikeCell, int.format(r.strike) + (r.strike === snap.atm ? '  ATM' : ''));
            o.tr.classList.toggle('oc-atm', r.strike === snap.atm);
            ceOi += r.ce.oi; peOi += r.pe.oi; ceVol += r.ce.volume; peVol += r.pe.volume;
        });

        $('ocPcr').textContent = ceOi > 0 ? (peOi / ceOi).toFixed(2) : '—';
        $('ocCeOi').textContent = int.format(ceOi);
        $('ocPeOi').textContent = int.format(peOi);
        $('ocCeVol').textContent = int.format(ceVol);
        $('ocPeVol').textContent = int.format(peVol);
    }

    // ---------------------------------------------------------------- status pill (LIVE / STALE / WAITING / CLOSED / OFFLINE / PAUSED)
    function updatePill() {
        let kind = 'connecting', text = 'Waiting for data…';
        const age = latest ? Math.max(0, Math.round((Date.now() - receivedAt) / 1000)) : null;
        if (hubState === 'offline') { kind = 'offline'; text = 'OFFLINE · reconnecting…'; }
        else if (paused) { kind = 'connecting'; text = 'PAUSED (feed keeps running)'; }
        else if (latest && latest.status === 'CLOSED') { kind = 'offline'; text = 'MARKET CLOSED · last values'; }
        else if (latest && latest.status === 'WAITING') { kind = 'connecting'; text = 'Waiting for the Upstox feed…'; }
        else if (latest && age > STALE_AFTER_SECONDS) { kind = 'offline'; text = 'STALE · last tick ' + age + 's ago'; }
        else if (latest) { kind = 'live'; text = 'LIVE · updated ' + age + 's ago · 1 s refresh'; }
        dot.className = 'status-dot status-' + kind;
        statusEl.textContent = text;
    }

    function accept(snap) {
        if (!snap) return;
        latest = snap;
        receivedAt = Date.now();
        if (!paused) { shown = snap; render(snap); }
        updatePill();
    }

    setInterval(updatePill, 1000);

    // ---------------------------------------------------------------- data
    const hub = window.AlgoLiveHub;
    if (hub) {
        hub.on('OptionChainChanged', accept);
        hub.onreconnecting(() => { hubState = 'offline'; updatePill(); });
        hub.onreconnected(() => { hubState = 'live'; updatePill(); firstPaint(); });
        hub.onclose(() => { hubState = 'offline'; updatePill(); });
        // The hub starts asynchronously in live.js; poll its state until it is connected.
        const wait = setInterval(() => {
            if (hub.state === 'Connected') { hubState = 'live'; clearInterval(wait); updatePill(); }
        }, 500);
    }

    async function firstPaint() {
        if (!chainUrl) return;
        try {
            const res = await fetch(chainUrl, { headers: { Accept: 'application/json' } });
            if (res.status === 200) {
                const snap = await res.json();
                if (!latest) { latest = snap; receivedAt = Date.now() - 60000; shown = snap; render(snap); updatePill(); }
            }
        } catch { /* worker unreachable: the Live page's own pill says so */ }
    }

    try {
        if (localStorage.getItem('liveTab') === 'chain') document.querySelector('[data-live-tab="chain"]')?.click();
    } catch { /* ignore */ }
    firstPaint();
})();
