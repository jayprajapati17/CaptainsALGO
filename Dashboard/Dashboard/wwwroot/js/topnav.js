// Top navigation: phone menu, "More" and account dropdowns. Closes on outside click, Escape and when a link is chosen.
(function () {
    'use strict';
    const burger = document.getElementById('tnBurger');
    const panel = document.getElementById('tnPanel');
    const groups = [
        { box: document.getElementById('tnMore'), btn: document.querySelector('#tnMore .tn-morebtn') },
        { box: document.getElementById('tnUser'), btn: document.querySelector('#tnUser .tn-chip') }
    ].filter(g => g.box && g.btn);

    function closeGroups(except) {
        for (const g of groups) if (g !== except) { g.box.classList.remove('open'); g.btn.setAttribute('aria-expanded', 'false'); }
    }
    function closePanel() {
        if (!burger || !panel) return;
        panel.classList.remove('open');
        burger.setAttribute('aria-expanded', 'false');
        burger.setAttribute('aria-label', 'Open menu');
    }

    for (const g of groups) {
        g.btn.addEventListener('click', ev => {
            ev.stopPropagation();
            const open = !g.box.classList.contains('open');
            closeGroups(g);
            g.box.classList.toggle('open', open);
            g.btn.setAttribute('aria-expanded', String(open));
        });
    }

    if (burger && panel) {
        burger.addEventListener('click', ev => {
            ev.stopPropagation();
            const open = !panel.classList.contains('open');
            panel.classList.toggle('open', open);
            burger.setAttribute('aria-expanded', String(open));
            burger.setAttribute('aria-label', open ? 'Close menu' : 'Open menu');
        });
    }

    document.addEventListener('click', ev => {
        if (!ev.target.closest('.tn-more, .tn-user')) closeGroups(null);
        if (panel && !ev.target.closest('.tn-panel, .tn-burger')) closePanel();
    });
    document.addEventListener('keydown', ev => {
        if (ev.key !== 'Escape') return;
        closeGroups(null);
        closePanel();
    });
})();