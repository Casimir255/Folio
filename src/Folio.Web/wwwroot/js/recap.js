// "Previously on…": a short recap of the story up to where you are, written by the server's local AI.
(() => {
    const $ = id => document.getElementById(id);
    const btn = $('recap-btn'), panel = $('recap-panel'), out = $('recap-body'), refresh = $('recap-refresh');
    const offer = $('recap-offer');
    if (!btn || !panel) return;
    const bookId = document.body.dataset.bookId;
    const OFFER_AFTER_DAYS = 3;
    let adapter = null, run = 0;

    const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };
    function show(...nodes) { out.replaceChildren(...nodes); }
    function waiting(message, progress) {
        const bar = el('div', 'recap-bar'); const fill = el('div'); fill.style.width = `${Math.round((progress ?? 0) * 100)}%`; bar.append(fill);
        show(el('div', 'recap-spinner'), el('p', 'recap-wait', message ?? 'Getting your recap ready…'), bar,
            el('p', 'recap-note', 'The first recap for a book takes longest; Folio saves its notes, so the next one is quicker. You can keep reading.'));
    }
    function result(r) {
        const nodes = (r.text || '').split(/\n{2,}/).map(p => el('p', 'recap-text', p.trim())).filter(p => p.textContent);
        show(...nodes, el('p', 'recap-note', r.chapter ? `Up to where you are in “${r.chapter}”. Nothing after it.` : 'Up to where you are. Nothing after it.'));
        refresh.hidden = false;
    }
    function failed(message) { show(el('p', 'recap-error', message)); refresh.hidden = false; }

    async function getRecap(fresh = false) {
        const token = ++run;
        refresh.hidden = true;
        const spot = adapter?.recapSpot?.();
        if (!spot) { failed('Open a page with text first.'); return; }
        waiting();
        let res;
        try {
            res = await folio.api(`/api/books/${bookId}/recap`, {
                method: 'POST', headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ ...spot, refresh: fresh }),
            });
        } catch { failed("Couldn't reach the server."); return; }
        const data = await res.json().catch(() => ({}));
        if (!res.ok) { failed(data.error ?? data.detail ?? `The server answered ${res.status}.`); return; }
        if (data.status === 'done' && data.result) { result(data.result); return; }
        // Watch the job until it's done.
        while (token === run) {
            await new Promise(r => setTimeout(r, 1500));
            if (token !== run) return;
            const jr = await folio.api(`/api/jobs/${data.id}`).catch(() => null);
            if (!jr?.ok) { failed("Lost track of the recap. Try again."); return; }
            const j = await jr.json();
            if (j.status === 'done') { result(j.result); return; }
            if (j.status === 'failed' || j.status === 'canceled') { failed(j.error ? `The recap didn't work: ${j.error}` : "The recap didn't work."); return; }
            waiting(j.status === 'queued' ? (j.message ?? 'Waiting for the AI to be free…') : j.message, j.progress);
        }
    }

    btn.addEventListener('click', () => { if (!panel.hidden) getRecap(); }); // the shell opens the panel first
    refresh.addEventListener('click', e => { e.preventDefault(); getRecap(true); });
    $('recap-offer-yes')?.addEventListener('click', () => { offer.hidden = true; if (panel.hidden) btn.click(); });
    $('recap-offer-no')?.addEventListener('click', () => { offer.hidden = true; });

    FolioReader.ready.then(async a => {
        adapter = a;
        if (!a.recapSpot) return;
        let ai = null;
        try { const r = await folio.api('/api/ai'); if (r.ok) ai = await r.json(); } catch { }
        if (!ai?.enabled || ai.features?.recaps === false) return;
        btn.hidden = false;
        // Back after a while, part-way through: offer a recap.
        const saved = FolioReader.savedAtOpen?.();
        const days = saved?.updatedAt ? (Date.now() - new Date(saved.updatedAt)) / 86400000 : 0;
        if (ai.ready && saved?.percent > 0.02 && saved.percent < 0.99 && days >= OFFER_AFTER_DAYS) {
            offer.hidden = false;
            setTimeout(() => { offer.hidden = true; }, 15000);
        }
    });
})();
