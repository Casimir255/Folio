// Reader chrome shared by the EPUB, PDF and comic readers: panels, settings, progress saving,
// bookmarks, highlights and notes, in-book search, and the word definition popup.
// Each format provides an adapter; see FolioReader.start below.
window.FolioReader = (() => {
    const $ = id => document.getElementById(id);
    const body = document.body;
    const bookId = body.dataset.bookId;
    const format = body.dataset.format;
    const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
    const json = (method, data) => ({ method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(data) });
    const colors = ['yellow', 'green', 'blue', 'pink', 'purple'];

    const settingsKey = 'folio.reader.settings';
    const settings = Object.assign({
        theme: 'light', fontSize: 100, flow: 'paginated', family: 'publisher', lineHeight: '1.6',
        margin: 0, align: 'book', paragraphs: 'book', letterSpacing: 0, columns: 'auto',
        customBg: '#fdf6e3', customFg: '#333333', customLink: '#9b4a1d',
        tapZones: 'off', ruler: 'off',
        pdfFit: 'page', pdfZoom: 100, cbzFit: 'height', cbzSpread: 'single', cbzDir: 'ltr',
    }, JSON.parse(localStorage.getItem(settingsKey) || '{}'));
    const limits = { fontSize: [60, 220], pdfZoom: [50, 300], margin: [0, 30], letterSpacing: [0, 15] };

    let adapter;
    let current = { location: null, percent: 0, chapter: null, excerpt: null };
    let annotations = [];

    // ---- toast ----
    let toastTimer;
    function toast(text) {
        const t = $('toast');
        t.textContent = text;
        t.hidden = false;
        clearTimeout(toastTimer);
        toastTimer = setTimeout(() => { t.hidden = true; }, 2200);
    }

    // ---- panels ----
    function closePanels() {
        document.querySelectorAll('.panel').forEach(p => { p.hidden = true; });
        document.querySelectorAll('[data-panel]').forEach(b => b.setAttribute('aria-expanded', 'false'));
    }
    document.querySelectorAll('[data-panel]').forEach(btn => btn.addEventListener('click', () => {
        const panel = $(btn.dataset.panel);
        const open = panel.hidden;
        closePanels();
        hidePop();
        panel.hidden = !open;
        btn.setAttribute('aria-expanded', String(open));
        if (open && panel.id === 'notes-panel') renderNotes();
        if (open && panel.id === 'search-panel') $('search-input').focus();
    }));

    // ---- settings ----
    document.querySelectorAll('[data-for]').forEach(el => { el.hidden = !el.dataset.for.split(' ').includes(format); });

    const settingListeners = [];
    function reflectSettings() {
        body.className = body.className.replace(/theme-\w+/, `theme-${settings.theme}`);
        body.style.setProperty('--custom-bg', settings.customBg);
        body.style.setProperty('--custom-fg', settings.customFg);
        body.style.setProperty('--custom-accent', settings.customLink);
        body.style.setProperty('--side-margin', `${settings.margin}%`);
        document.querySelectorAll('[data-set]').forEach(b => b.classList.toggle('active', String(settings[b.dataset.set]) === b.dataset.value));
        document.querySelectorAll('[data-show]').forEach(o => { o.textContent = settings[o.dataset.show] + (o.dataset.suffix || ''); });
        settingListeners.forEach(fn => fn(settings));
    }
    /** Changes one or more settings, keeps them on this device and lays the page out again. */
    function change(patch) {
        const keys = Object.keys(patch).filter(k => k in settings && settings[k] !== patch[k]);
        if (!keys.length) return;
        for (const k of keys) settings[k] = patch[k];
        localStorage.setItem(settingsKey, JSON.stringify(settings));
        reflectSettings();
        // Pages or scroll is the one change that needs the book opened again, so it goes for all of them.
        adapter?.applySettings(settings, keys.includes('flow') ? 'flow' : keys.length === 1 ? keys[0] : 'several');
    }
    $('settings-panel').addEventListener('click', e => {
        const b = e.target.closest('button');
        if (!b) return;
        if (b.dataset.set) change({ [b.dataset.set]: b.dataset.value });
        else if (b.dataset.step) {
            const key = b.dataset.step, [min, max] = limits[key];
            change({ [key]: Math.min(max, Math.max(min, Number(settings[key]) + Number(b.dataset.value))) });
        }
    });

    // ---- progress ----
    let saveTimer;
    const pendingKey = 'folio.pendingProgress';
    function queueProgress(id, data) {
        const pending = JSON.parse(localStorage.getItem(pendingKey) || '{}');
        pending[id] = data;
        localStorage.setItem(pendingKey, JSON.stringify(pending));
    }
    async function flushPending() {
        const pending = JSON.parse(localStorage.getItem(pendingKey) || '{}');
        for (const [id, data] of Object.entries(pending)) {
            try {
                const res = await folio.api(`/api/books/${id}/progress`, json('PUT', data));
                if (res.ok || res.status === 404) { delete pending[id]; }
            } catch { break; }
        }
        localStorage.setItem(pendingKey, JSON.stringify(pending));
    }
    window.addEventListener('online', flushPending);
    if (navigator.onLine) flushPending();

    function saveProgress(keepalive = false) {
        clearTimeout(saveTimer);
        if (!current.location) return;
        const data = { location: current.location, percent: current.percent };
        if (!navigator.onLine) { queueProgress(bookId, data); return; }
        folio.api(`/api/books/${bookId}/progress`, { ...json('PUT', data), keepalive })
            .then(res => { if (!res.ok && res.status >= 500) queueProgress(bookId, data); })
            .catch(() => queueProgress(bookId, data));
    }
    window.addEventListener('pagehide', () => saveProgress(true));
    document.addEventListener('visibilitychange', () => { if (document.visibilityState === 'hidden') saveProgress(true); });

    // ---- reading time for stats ----
    // A second counts while the page is visible and the reader did something in the last five minutes.
    const activityKey = 'folio.pendingActivity';
    let lastInput = Date.now(), activeSeconds = 0, pagesTurned = 0;
    const localDate = () => { const d = new Date(); return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`; };
    let activityDate = localDate();
    const touch = () => { lastInput = Date.now(); };
    ['pointerdown', 'keydown', 'wheel', 'touchstart'].forEach(t => document.addEventListener(t, touch, { passive: true }));
    setInterval(() => {
        if (document.visibilityState === 'visible' && Date.now() - lastInput < 5 * 60 * 1000) activeSeconds++;
        if (localDate() !== activityDate) sendActivity(); // reading past midnight starts a new day
        if (activeSeconds >= 60) sendActivity();
    }, 1000);
    function queueActivity(entry) {
        const pending = JSON.parse(localStorage.getItem(activityKey) || '[]');
        const same = pending.find(p => p.bookId === entry.bookId && p.date === entry.date);
        if (same) { same.seconds += entry.seconds; same.pages += entry.pages; } else pending.push(entry);
        localStorage.setItem(activityKey, JSON.stringify(pending));
    }
    async function flushActivity() {
        const pending = JSON.parse(localStorage.getItem(activityKey) || '[]');
        const left = [];
        for (const p of pending) {
            try {
                const res = await folio.api(`/api/books/${p.bookId}/activity`, json('POST', p));
                if (!res.ok && res.status >= 500) left.push(p);
            } catch { left.push(p); }
        }
        localStorage.setItem(activityKey, JSON.stringify(left));
    }
    function sendActivity(keepalive = false) {
        const entry = { bookId, date: activityDate, seconds: activeSeconds, pages: pagesTurned };
        activeSeconds = 0; pagesTurned = 0; activityDate = localDate();
        if (entry.seconds < 1 && entry.pages < 1) return;
        if (!navigator.onLine) { queueActivity(entry); return; }
        folio.api(`/api/books/${bookId}/activity`, { ...json('POST', entry), keepalive })
            .then(res => { if (!res.ok && res.status >= 500) queueActivity(entry); })
            .catch(() => queueActivity(entry));
    }
    window.addEventListener('online', flushActivity);
    if (navigator.onLine) flushActivity();
    window.addEventListener('pagehide', () => sendActivity(true));
    document.addEventListener('visibilitychange', () => { if (document.visibilityState === 'hidden') sendActivity(true); else touch(); });

    let scrubbing = false;
    const scrubber = $('scrubber');
    scrubber.addEventListener('input', () => { scrubbing = true; $('percent').textContent = `${Math.round(scrubber.value / 10)}%`; });
    scrubber.addEventListener('change', () => {
        scrubbing = false;
        const loc = adapter.percentToLocation(scrubber.value / 1000);
        if (loc) adapter.goTo(loc);
    });

    const relocateListeners = [];
    function relocated(state) {
        queueMicrotask(() => relocateListeners.forEach(fn => { try { fn(state); } catch (e) { console.error(e); } }));
        if (current.location && state.location && state.location !== current.location) { pagesTurned++; touch(); }
        Object.assign(current, state);
        $('percent').textContent = `${Math.round(current.percent * 100)}%`;
        if (!scrubbing) scrubber.value = Math.round(current.percent * 1000);
        if (current.chapter) $('chapter-label').textContent = current.chapter;
        document.querySelectorAll('#toc a').forEach(a => a.classList.toggle('current', a.dataset.chapter === current.chapter));
        updateBookmarkButton();
        clearTimeout(saveTimer);
        saveTimer = setTimeout(saveProgress, 1500);
        hidePop();
    }

    // ---- navigation ----
    $('next').addEventListener('click', () => adapter.next());
    $('prev').addEventListener('click', () => adapter.prev());
    function onKey(e) {
        if (e.target.closest?.('input, textarea')) return;
        if (e.key === 'ArrowRight' || e.key === 'PageDown' || e.key === ' ') adapter.next();
        else if (e.key === 'ArrowLeft' || e.key === 'PageUp') adapter.prev();
        else if (e.key === 'Escape') { closePanels(); hidePop(); }
    }
    document.addEventListener('keyup', onKey);

    // ---- table of contents ----
    async function buildToc() {
        const items = await adapter.toc();
        const toc = $('toc');
        if (!items.length) { toc.innerHTML = '<p class="muted">No table of contents.</p>'; return; }
        for (const item of items) {
            const a = document.createElement('a');
            a.href = '#';
            a.textContent = item.label;
            a.dataset.chapter = item.label;
            a.style.paddingLeft = `${1 + item.depth}rem`;
            a.addEventListener('click', e => { e.preventDefault(); adapter.goTo(item.location); closePanels(); });
            toc.appendChild(a);
        }
    }

    // ---- annotations ----
    async function loadAnnotations() {
        const res = await folio.api(`/api/books/${bookId}/annotations`);
        annotations = res.ok ? await res.json() : [];
        for (const a of annotations) if (a.kind !== 'Bookmark') adapter.drawHighlight?.(a);
        updateBookmarkButton();
    }

    async function createAnnotation(data) {
        const res = await folio.api(`/api/books/${bookId}/annotations`, json('POST', data));
        if (!res.ok) { toast('Could not save that.'); return null; }
        const a = await res.json();
        annotations.push(a);
        if (a.kind !== 'Bookmark') adapter.drawHighlight?.(a);
        return a;
    }

    async function updateAnnotation(id, data) {
        const res = await folio.api(`/api/annotations/${id}`, json('PATCH', data));
        if (!res.ok) return null;
        const a = await res.json();
        const i = annotations.findIndex(x => x.id === id);
        if (i >= 0) { adapter.removeHighlight?.(annotations[i]); annotations[i] = a; }
        if (a.kind !== 'Bookmark') adapter.drawHighlight?.(a);
        return a;
    }

    async function deleteAnnotation(id) {
        const res = await folio.api(`/api/annotations/${id}`, { method: 'DELETE' });
        if (!res.ok) return;
        const a = annotations.find(x => x.id === id);
        if (a) adapter.removeHighlight?.(a);
        annotations = annotations.filter(x => x.id !== id);
    }

    function renderNotes() {
        const list = $('notes-list');
        if (!annotations.length) {
            list.innerHTML = '<p class="muted">Select text to highlight it or add a note. Tap 🔖 to bookmark a page.</p>';
            return;
        }
        const sorted = [...annotations].sort((a, b) => a.percent - b.percent);
        list.innerHTML = sorted.map(a => `
            <div class="note-item hl-${a.color}" data-id="${a.id}">
                <div class="note-meta">${a.kind === 'Bookmark' ? '🔖 Bookmark' : a.kind === 'Note' ? '✎ Note' : 'Highlight'} · ${esc(a.chapter ?? '')} · ${Math.round(a.percent * 100)}%
                    <button class="link" data-del="${a.id}" aria-label="Delete">Delete</button></div>
                ${a.quote ? `<div class="note-quote">${esc(a.quote)}</div>` : ''}
                ${a.note ? `<div class="note-text">${esc(a.note)}</div>` : ''}
            </div>`).join('');
    }
    $('notes-list').addEventListener('click', async e => {
        const del = e.target.closest('[data-del]');
        if (del) { e.stopPropagation(); await deleteAnnotation(del.dataset.del); renderNotes(); updateBookmarkButton(); return; }
        const item = e.target.closest('.note-item');
        if (!item) return;
        const a = annotations.find(x => x.id === item.dataset.id);
        if (a) { adapter.goTo(a.location); closePanels(); }
    });

    // ---- bookmarks ----
    function bookmarkHere() {
        return annotations.find(a => a.kind === 'Bookmark' && adapter.inView(a.location));
    }
    function updateBookmarkButton() {
        const on = !!bookmarkHere();
        $('bookmark-btn').setAttribute('aria-pressed', String(on));
        $('bookmark-btn').classList.toggle('on', on);
    }
    $('bookmark-btn').addEventListener('click', async () => {
        const existing = bookmarkHere();
        if (existing) {
            await deleteAnnotation(existing.id);
            toast('Bookmark removed');
        } else if (current.location) {
            await createAnnotation({
                kind: 'Bookmark', location: current.location, quote: current.excerpt,
                chapter: current.chapter, percent: current.percent,
            });
            toast('Page bookmarked');
        }
        updateBookmarkButton();
    });

    // ---- selection popup: highlight, note, define, copy ----
    const pop = $('selection-pop');
    let pending = null; // { location, quote, chapter, percent } for a new selection, or { annotation } for an existing one

    function hidePop() {
        pop.hidden = true;
        pending = null;
    }

    function place(rect) {
        pop.hidden = false;
        const w = pop.offsetWidth, h = pop.offsetHeight;
        let left = rect.left + rect.width / 2 - w / 2;
        left = Math.max(8, Math.min(left, innerWidth - w - 8));
        let top = rect.top - h - 10;
        if (top < 60) top = rect.bottom + 10;
        top = Math.min(top, innerHeight - h - 8);
        pop.style.left = `${left}px`;
        pop.style.top = `${top}px`;
    }

    const singleWord = s => /^[\p{L}][\p{L}'’-]{0,48}$/u.test(s.trim());

    function selectionMenu(sel, rect) {
        pending = sel;
        const word = singleWord(sel.quote);
        pop.innerHTML = `
            <div class="pop-row">
                ${colors.map(c => `<button class="dot hl-${c}" data-color="${c}" aria-label="Highlight ${c}"></button>`).join('')}
                <span class="sep"></span>
                <button data-act="note">Note</button>
                ${word ? '<button data-act="define">Define</button>' : ''}
                ${window.folioStory?.canAsk(sel.quote) ? '<button data-act="whois" title="Who or what is this, from what you\'ve read so far">Who\'s this?</button>' : ''}
                <button data-act="copy">Copy</button>
                ${adapter.speech ? '<button data-act="listen" title="Read aloud from here">🎧 Listen</button>' : ''}
            </div>
            <div class="pop-extra"></div>`;
        place(rect);
        if (word && settings.autoDefine !== false && sel.autoDefine) define(sel.quote.trim(), rect);
    }

    function existingMenu(annotation, rect) {
        pending = { annotation };
        pop.innerHTML = `
            <div class="pop-row">
                ${colors.map(c => `<button class="dot hl-${c} ${c === annotation.color ? 'current' : ''}" data-color="${c}" aria-label="Change to ${c}"></button>`).join('')}
                <span class="sep"></span>
                <button data-act="note">${annotation.note ? 'Edit note' : 'Note'}</button>
                <button data-act="copy">Copy</button>
                ${adapter.speech ? '<button data-act="listen" title="Read aloud from here">🎧</button>' : ''}
                <button data-act="delete" class="danger">Delete</button>
            </div>
            ${annotation.note ? `<div class="pop-note">${esc(annotation.note)}</div>` : ''}
            <div class="pop-extra"></div>`;
        place(rect);
    }

    function noteEditor(initial, onSave) {
        const extra = pop.querySelector('.pop-extra');
        extra.innerHTML = `<textarea rows="3" placeholder="Write a note…">${esc(initial ?? '')}</textarea>
            <div class="pop-actions"><button data-act="cancel-note">Cancel</button><button data-act="save-note" class="primary">Save note</button></div>`;
        pop.querySelector('.pop-note')?.remove();
        const ta = extra.querySelector('textarea');
        ta.focus();
        extra.querySelector('[data-act=save-note]').onclick = () => onSave(ta.value);
        extra.querySelector('[data-act=cancel-note]').onclick = hidePop;
        place(pop._rect);
    }

    async function define(word, rect) {
        const extra = pop.querySelector('.pop-extra');
        extra.innerHTML = '<div class="definition muted">Looking up…</div>';
        place(rect);
        try {
            const res = await folio.api(`/api/dictionary/${encodeURIComponent(word.replace(/’/g, "'"))}`);
            if (!pop.contains(extra)) return;
            if (!res.ok) {
                extra.innerHTML = res.status === 404
                    ? `<div class="definition muted">No definition found for “${esc(word)}”.</div>`
                    : '<div class="definition muted">The dictionary is not reachable right now.</div>';
                place(rect);
                return;
            }
            const d = await res.json();
            extra.innerHTML = `<div class="definition">
                <div class="def-word">${esc(d.word)} ${d.phonetic ? `<span class="muted">${esc(d.phonetic)}</span>` : ''}</div>
                ${d.meanings.slice(0, 3).map(m => `<div class="def-pos">${esc(m.partOfSpeech)}</div><ol>${m.definitions.slice(0, 2).map(x =>
                    `<li>${esc(x.text)}${x.example ? `<div class="def-ex">“${esc(x.example)}”</div>` : ''}</li>`).join('')}</ol>`).join('')}
            </div>`;
            place(rect);
        } catch {
            extra.innerHTML = '<div class="definition muted">The dictionary is not reachable right now.</div>';
        }
    }

    pop.addEventListener('mousedown', e => { if (!e.target.closest('textarea')) e.preventDefault(); }); // keep the selection
    pop.addEventListener('click', async e => {
        const b = e.target.closest('button');
        if (!b || !pending) return;
        const p = pending;
        if (b.dataset.color) {
            if (p.annotation) await updateAnnotation(p.annotation.id, { color: b.dataset.color });
            else await createAnnotation({ kind: 'Highlight', color: b.dataset.color, location: p.location, quote: p.quote, chapter: p.chapter, percent: p.percent });
            adapter.clearSelection?.();
            hidePop();
        } else if (b.dataset.act === 'note') {
            noteEditor(p.annotation?.note, async text => {
                if (p.annotation) await updateAnnotation(p.annotation.id, { note: text, kind: p.annotation.kind === 'Highlight' && text ? 'Note' : undefined });
                else await createAnnotation({ kind: 'Note', color: 'yellow', location: p.location, quote: p.quote, note: text, chapter: p.chapter, percent: p.percent });
                adapter.clearSelection?.();
                hidePop();
                toast('Note saved');
            });
        } else if (b.dataset.act === 'define') {
            define(p.quote.trim(), pop._rect);
        } else if (b.dataset.act === 'whois') {
            window.folioStory.whoIs(p.quote, pop.querySelector('.pop-extra'), () => place(pop._rect));
        } else if (b.dataset.act === 'copy') {
            const text = p.annotation?.quote ?? p.quote;
            try { await navigator.clipboard.writeText(text); toast('Copied'); } catch { toast('Could not copy'); }
            hidePop();
        } else if (b.dataset.act === 'listen') {
            const location = p.annotation?.location ?? p.location;
            const quote = p.annotation?.quote ?? p.quote;
            adapter.clearSelection?.();
            hidePop();
            window.folioListen?.startAt({ location, quote });
        } else if (b.dataset.act === 'delete') {
            await deleteAnnotation(p.annotation.id);
            hidePop();
        }
    });

    function selected(sel) {
        closePanels();
        pop._rect = sel.rect;
        selectionMenu(sel, sel.rect);
    }

    function highlightClicked(id, rect) {
        const a = annotations.find(x => x.id === id);
        if (!a) return;
        closePanels();
        pop._rect = rect;
        existingMenu(a, rect);
    }

    document.addEventListener('mousedown', e => { if (!pop.hidden && !pop.contains(e.target)) hidePop(); });

    // ---- search in book ----
    $('search-form').addEventListener('submit', async e => {
        e.preventDefault();
        const q = $('search-input').value.trim();
        const out = $('search-results');
        if (!q) return;
        out.innerHTML = '<p class="muted">Searching…</p>';
        const res = await folio.api(`/api/books/${bookId}/search?q=${encodeURIComponent(q)}`);
        const hits = res.ok ? await res.json() : [];
        if (!hits.length) { out.innerHTML = `<p class="muted">No matches for “${esc(q)}”.</p>`; return; }
        out.innerHTML = hits.map((h, i) => `<button class="hit" data-i="${i}"><span class="hit-chapter">${esc(h.chapter)}</span><span class="hit-snippet">${h.snippetHtml}</span></button>`).join('');
        out.onclick = ev => {
            const btn = ev.target.closest('.hit');
            if (!btn) return;
            adapter.searchHit(hits[Number(btn.dataset.i)], q);
            closePanels();
        };
    });

    // ---- start ----
    async function start(a) {
        adapter = a;
        // What else has to be known before the first page is drawn (your own fonts, the look saved to your account).
        await Promise.race([Promise.allSettled(beforeOpen.map(fn => fn())), new Promise(r => setTimeout(r, 3000))]);
        reflectSettings();
        let saved = null;
        try {
            const res = await folio.api(`/api/books/${bookId}/progress`);
            if (res.ok) saved = await res.json();
        } catch { /* open from the start */ }
        savedAtOpen = saved;
        try {
            await adapter.open({
                bookId, settings, saved, at: body.dataset.at || null, q: body.dataset.q || null,
                relocated, selected, highlightClicked, onKey, toast,
            });
        } catch (e) {
            console.error(e);
            $('loading').textContent = `Could not open this book. ${e.message ?? ''}`;
            return;
        }
        $('loading').hidden = true;
        buildToc();
        loadAnnotations();
        resolveReady(adapter);
    }

    const beforeOpen = [];
    let resolveReady, savedAtOpen = null;
    const ready = new Promise(r => { resolveReady = r; });

    function scrubberReady() { scrubber.disabled = false; }

    return {
        start, scrubberReady, settings, change, limits, format,
        isNewDevice: !localStorage.getItem(settingsKey),
        beforeOpen: fn => beforeOpen.push(fn),
        onSettings: fn => settingListeners.push(fn),
        next: () => adapter.next(), prev: () => adapter.prev(),
        popupOpen: () => !pop.hidden,
        panelOpen: () => [...document.querySelectorAll('.panel')].some(p => !p.hidden),
        esc, toast, ready,
        /** Reading progress as it was when the book was opened (before this visit moved it). */
        savedAtOpen: () => savedAtOpen,
        /** Saves a more exact place than the top of the page, e.g. the sentence being read aloud. */
        remember(location) {
            if (!location) return;
            current.location = location;
            clearTimeout(saveTimer);
            saveTimer = setTimeout(saveProgress, 1500);
        },
        onRelocated: fn => relocateListeners.push(fn),
        closePanels,
    };
})();
