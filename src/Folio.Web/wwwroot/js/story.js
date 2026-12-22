// Reading help from the server's local AI that never looks past where you are:
// the story so far (chapter by chapter), a glossary of people, places and terms, and "Who's this?".
(() => {
    const $ = id => document.getElementById(id);
    const btn = $('story-btn'), panel = $('story-panel'), body = $('story-body');
    if (!btn || !panel) return;
    const bookId = document.body.dataset.bookId;
    const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };
    let adapter = null, ai = null, tab = 'story', data = null, timer = null, filter = '';

    // ---- the panel ----
    function setTab(t) {
        tab = t;
        $('story-tab-story').setAttribute('aria-selected', String(t === 'story'));
        $('story-tab-glossary').setAttribute('aria-selected', String(t === 'glossary'));
        draw();
    }
    $('story-tab-story').addEventListener('click', () => setTab('story'));
    $('story-tab-glossary').addEventListener('click', () => setTab('glossary'));

    async function load() {
        clearTimeout(timer);
        const spot = adapter?.recapSpot?.();
        if (!spot) { body.replaceChildren(el('p', 'recap-note', 'Open a page with text first.')); return; }
        const res = await folio.api(`/api/books/${bookId}/story?href=${encodeURIComponent(spot.href)}`).catch(() => null);
        if (!res?.ok) { body.replaceChildren(el('p', 'recap-error', "Couldn't load the story so far.")); return; }
        data = await res.json();
        draw();
        // Still being written in the background: look again in a bit while the panel is open.
        if (data.working && !panel.hidden) timer = setTimeout(load, 6000);
    }

    function working() {
        if (!data?.working) return null;
        const box = el('div', 'story-working');
        box.append(el('div', 'recap-spinner'), el('p', 'recap-wait', data.message ?? 'The server is reading the chapters before here…'));
        if (data.progress != null) {
            const bar = el('div', 'recap-bar'); const fill = el('div'); fill.style.width = `${Math.round(data.progress * 100)}%`; bar.append(fill);
            box.append(bar);
        }
        return box;
    }

    function draw() {
        if (!data) return;
        const nodes = [];
        if (!data.ai?.ready) nodes.push(el('p', 'recap-note', data.ai?.enabled ? 'The AI model is still downloading on the server.' : 'AI features are off on this server.'));
        if (tab === 'story') {
            if (!data.parts.length) nodes.push(el('p', 'recap-note', "You're in the first chapter, so there's nothing before here yet."));
            const list = el('ol', 'story-timeline');
            for (const p of data.parts) {
                const li = el('li');
                li.append(el('div', 'story-chapter', p.title));
                li.append(p.summary ? el('p', 'recap-text', p.summary) : el('p', 'recap-note', 'Not summarized yet.'));
                list.append(li);
            }
            if (data.current) {
                const here = el('li', 'story-here');
                here.append(el('div', 'story-chapter', `${data.current}: you are here`));
                list.append(here);
            }
            nodes.push(list);
        } else {
            const search = el('input', 'story-search'); search.type = 'search'; search.placeholder = 'Find a name'; search.value = filter;
            search.setAttribute('aria-label', 'Find a name');
            search.addEventListener('input', () => { filter = search.value; drawGlossary(listEl); });
            const listEl = el('div', 'story-glossary');
            nodes.push(search, listEl);
            drawGlossary(listEl);
        }
        const w = working();
        if (w) nodes.push(w);
        nodes.push(el('p', 'recap-note', 'Only from the chapters before the one you\'re reading, so nothing ahead is given away.'));
        body.replaceChildren(...nodes);
    }

    const TYPE_LABEL = { character: 'People', place: 'Places', group: 'Groups', thing: 'Things', term: 'Terms' };
    function drawGlossary(listEl) {
        const q = filter.trim().toLowerCase();
        const entries = (data.glossary ?? []).filter(g => !q || g.name.toLowerCase().includes(q));
        listEl.replaceChildren();
        if (!data.glossary?.length) { listEl.append(el('p', 'recap-note', data.working ? 'The glossary is being written.' : 'Nothing in the glossary yet.')); return; }
        if (!entries.length) { listEl.append(el('p', 'recap-note', 'Nobody by that name yet.')); return; }
        for (const type of Object.keys(TYPE_LABEL)) {
            const group = entries.filter(g => g.type === type);
            if (!group.length) continue;
            listEl.append(el('div', 'panel-head cast-head', TYPE_LABEL[type]));
            for (const g of group) {
                const item = el('div', 'story-entry');
                item.append(el('div', 'story-name', g.name), el('div', 'story-note', g.note), el('div', 'recap-note', `First seen: ${g.firstChapter}`));
                listEl.append(item);
            }
        }
    }

    btn.addEventListener('click', () => { if (!panel.hidden) load(); }); // the shell opens the panel first

    // ---- "Who's this?" from the selection menu ----
    const looksLikeName = s => {
        const t = s.trim().replace(/[“”"‘’',.!?:;]+$/u, '').replace(/^[“”"‘’']+/u, '');
        return t.length >= 2 && t.length <= 60 && t.split(/\s+/).length <= 4 && /^\p{Lu}/u.test(t);
    };
    async function whoIs(name, out, relayout) {
        const spot = adapter?.recapSpot?.();
        if (!spot) return;
        const show = (...nodes) => { out.replaceChildren(...nodes); relayout?.(); };
        show(el('div', 'definition muted', 'Looking back through what you\'ve read…'));
        let res;
        try {
            res = await folio.api(`/api/books/${bookId}/whois`, {
                method: 'POST', headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ name: name.trim(), ...spot }),
            });
        } catch { show(el('div', 'definition muted', "Couldn't reach the server.")); return; }
        let d = await res.json().catch(() => ({}));
        if (!res.ok) { show(el('div', 'definition muted', d.error ?? "Couldn't ask.")); return; }
        while (d.status !== 'done') {
            if (!out.isConnected) return;
            await new Promise(r => setTimeout(r, 1200));
            const jr = await folio.api(`/api/jobs/${d.id}`).catch(() => null);
            if (!jr?.ok) { show(el('div', 'definition muted', 'Lost track of it. Try again.')); return; }
            d = await jr.json();
            if (d.status === 'failed' || d.status === 'canceled') { show(el('div', 'definition muted', d.error ?? "It didn't work.")); return; }
            if (d.message) out.firstChild && (out.firstChild.textContent = d.message + '…');
        }
        const box = el('div', 'definition');
        box.append(el('div', 'def-word', d.result.name), el('div', null, d.result.text));
        if (d.result.found) box.append(el('div', 'def-ex', 'From what you\'ve read so far.'));
        show(box);
    }

    window.folioStory = { canAsk: s => !!ai?.enabled && ai.features?.whoIs !== false && looksLikeName(s), whoIs };

    FolioReader.ready.then(async a => {
        adapter = a;
        if (!a.recapSpot) return;
        try { const r = await folio.api('/api/ai'); if (r.ok) ai = await r.json(); } catch { }
        if (ai?.enabled && ai.features?.story !== false) btn.hidden = false;
    });
})();
