(async () => {
    const bookId = document.body.dataset.bookId;
    const $ = id => document.getElementById(id);
    const settingsKey = 'folio.reader.settings';
    const locationsKey = `folio.locations.${bookId}`;

    const themes = {
        light: { bg: '#fbfaf7', fg: '#1d1d1f', link: '#2b5fab' },
        sepia: { bg: '#f4ecd8', fg: '#3b2f22', link: '#7a4b1f' },
        dark:  { bg: '#16181c', fg: '#d6d3cc', link: '#8fb4ff' },
    };
    const families = {
        publisher: null,
        serif: 'Georgia, "Iowan Old Style", "Times New Roman", serif',
        sans: 'system-ui, -apple-system, "Segoe UI", Roboto, sans-serif',
    };

    const settings = Object.assign(
        { theme: 'light', fontSize: 100, flow: 'paginated', family: 'publisher' },
        JSON.parse(localStorage.getItem(settingsKey) || '{}'));
    const saveSettings = () => localStorage.setItem(settingsKey, JSON.stringify(settings));

    // Load the file and the saved position together.
    let fileRes, saved;
    try {
        [fileRes, saved] = await Promise.all([
            folio.api(`/api/books/${bookId}/file`),
            folio.api(`/api/books/${bookId}/progress`).then(r => r.ok ? r.json() : null),
        ]);
        if (!fileRes.ok) throw new Error(`Server answered ${fileRes.status}`);
    } catch (e) {
        $('loading').textContent = `Could not open this book. ${e.message}`;
        return;
    }

    const book = ePub(await fileRes.arrayBuffer());
    let rendition;
    let currentCfi = saved?.location || null;
    let percent = saved?.percent || 0;

    function createRendition() {
        if (rendition) rendition.destroy();
        $('viewer').innerHTML = '';
        document.body.classList.toggle('flow-scroll', settings.flow !== 'paginated');
        rendition = book.renderTo('viewer', {
            width: '100%',
            height: '100%',
            flow: settings.flow,
            manager: settings.flow === 'paginated' ? 'default' : 'continuous',
            spread: 'auto',
            minSpreadWidth: 1000,
            allowScriptedContent: false,
        });
        for (const [name, t] of Object.entries(themes)) {
            rendition.themes.register(name, {
                'html, body': { background: `${t.bg} !important`, color: `${t.fg} !important` },
                'a, a:link, a:visited': { color: `${t.link} !important` },
                'p': { 'line-height': '1.6' },
            });
        }
        applySettings();
        rendition.on('relocated', onRelocated);
        rendition.on('keyup', onKey);
        rendition.on('click', closePanels);
        return rendition.display(currentCfi || undefined);
    }

    function applySettings() {
        const t = themes[settings.theme] ?? themes.light;
        document.body.className = document.body.className.replace(/theme-\w+/, `theme-${settings.theme}`);
        document.body.classList.toggle('flow-scroll', settings.flow !== 'paginated');
        rendition.themes.select(settings.theme);
        rendition.themes.fontSize(`${settings.fontSize}%`);
        const family = families[settings.family];
        rendition.themes.override('font-family', family ?? '', !!family);
        document.documentElement.style.setProperty('--reader-bg', t.bg);
        $('font-size').textContent = `${settings.fontSize}%`;
        document.querySelectorAll('[data-theme]').forEach(b => b.classList.toggle('active', b.dataset.theme === settings.theme));
        document.querySelectorAll('[data-flow]').forEach(b => b.classList.toggle('active', b.dataset.flow === settings.flow));
        document.querySelectorAll('[data-family]').forEach(b => b.classList.toggle('active', b.dataset.family === settings.family));
    }

    // ---- progress ----
    let saveTimer;
    function scheduleSave() {
        clearTimeout(saveTimer);
        saveTimer = setTimeout(saveProgress, 1500);
    }
    function saveProgress(keepalive = false) {
        clearTimeout(saveTimer);
        if (!currentCfi) return;
        return folio.api(`/api/books/${bookId}/progress`, {
            method: 'PUT',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ location: currentCfi, percent }),
            keepalive,
        }).catch(() => { /* try again on the next page turn */ });
    }

    function onRelocated(loc) {
        currentCfi = loc.start.cfi;
        if (book.locations.length()) {
            percent = book.locations.percentageFromCfi(currentCfi) ?? percent;
        }
        if (loc.atEnd) percent = 1;
        updateProgressUi();
        updateChapter(loc.start.href);
        scheduleSave();
    }

    function updateProgressUi() {
        $('percent').textContent = `${Math.round(percent * 100)}%`;
        if (!scrubbing) $('scrubber').value = Math.round(percent * 1000);
    }

    // ---- table of contents ----
    let tocItems = [];
    function flatten(items, depth = 0) {
        return items.flatMap(i => [{ ...i, depth }, ...flatten(i.subitems || [], depth + 1)]);
    }
    function updateChapter(href) {
        const base = href?.split('#')[0];
        const item = tocItems.find(i => i.href.split('#')[0].endsWith(base) || base?.endsWith(i.href.split('#')[0]));
        if (item) $('chapter-label').textContent = item.label.trim();
        document.querySelectorAll('#toc a').forEach(a => a.classList.toggle('current', a.dataset.href === item?.href));
    }

    book.loaded.navigation.then(nav => {
        tocItems = flatten(nav.toc);
        const toc = $('toc');
        for (const item of tocItems) {
            const a = document.createElement('a');
            a.href = '#';
            a.textContent = item.label.trim();
            a.dataset.href = item.href;
            a.style.paddingLeft = `${1 + item.depth}rem`;
            a.addEventListener('click', e => {
                e.preventDefault();
                rendition.display(item.href);
                closePanels();
            });
            toc.appendChild(a);
        }
        if (!tocItems.length) toc.innerHTML = '<p class="muted">This book has no table of contents.</p>';
    });

    // ---- panels ----
    function togglePanel(panel, btn) {
        const open = panel.hidden;
        closePanels();
        panel.hidden = !open;
        btn.setAttribute('aria-expanded', String(open));
    }
    function closePanels() {
        $('toc-panel').hidden = true;
        $('settings-panel').hidden = true;
        $('toc-btn').setAttribute('aria-expanded', 'false');
        $('settings-btn').setAttribute('aria-expanded', 'false');
    }
    $('toc-btn').addEventListener('click', () => togglePanel($('toc-panel'), $('toc-btn')));
    $('settings-btn').addEventListener('click', () => togglePanel($('settings-panel'), $('settings-btn')));

    $('settings-panel').addEventListener('click', async e => {
        const b = e.target.closest('button');
        if (!b) return;
        if (b.dataset.font) settings.fontSize = Math.min(200, Math.max(60, settings.fontSize + Number(b.dataset.font) * 10));
        if (b.dataset.theme) settings.theme = b.dataset.theme;
        if (b.dataset.family) settings.family = b.dataset.family;
        saveSettings();
        if (b.dataset.flow && b.dataset.flow !== settings.flow) {
            settings.flow = b.dataset.flow;
            saveSettings();
            await createRendition();
            return;
        }
        applySettings();
    });

    // ---- navigation ----
    const next = () => rendition.next();
    const prev = () => rendition.prev();
    $('next').addEventListener('click', next);
    $('prev').addEventListener('click', prev);
    function onKey(e) {
        if (e.key === 'ArrowRight' || e.key === 'PageDown') next();
        else if (e.key === 'ArrowLeft' || e.key === 'PageUp') prev();
        else if (e.key === 'Escape') closePanels();
    }
    document.addEventListener('keyup', onKey);

    // Swipe on touch screens.
    let touchX = null;
    $('viewer').addEventListener('touchstart', e => { touchX = e.changedTouches[0].screenX; }, { passive: true });
    $('viewer').addEventListener('touchend', e => {
        if (touchX === null || settings.flow !== 'paginated') return;
        const dx = e.changedTouches[0].screenX - touchX;
        if (Math.abs(dx) > 50) (dx < 0 ? next : prev)();
        touchX = null;
    }, { passive: true });

    let scrubbing = false;
    const scrubber = $('scrubber');
    scrubber.addEventListener('input', () => {
        scrubbing = true;
        $('percent').textContent = `${Math.round(scrubber.value / 10)}%`;
    });
    scrubber.addEventListener('change', () => {
        scrubbing = false;
        const cfi = book.locations.cfiFromPercentage(scrubber.value / 1000);
        if (cfi) rendition.display(cfi);
    });

    window.addEventListener('pagehide', () => saveProgress(true));
    document.addEventListener('visibilitychange', () => {
        if (document.visibilityState === 'hidden') saveProgress(true);
    });

    // ---- start ----
    try {
        await createRendition();
    } catch (e) {
        // A saved position that no longer resolves should not block the book.
        currentCfi = null;
        await createRendition();
    }
    $('loading').hidden = true;

    // Locations give real percentages. They take a moment on long books, so cache them.
    await book.ready;
    const cached = localStorage.getItem(locationsKey);
    if (cached) {
        book.locations.load(cached);
    } else {
        await book.locations.generate(1200);
        try { localStorage.setItem(locationsKey, book.locations.save()); } catch { /* storage full */ }
    }
    scrubber.disabled = false;
    if (currentCfi) {
        percent = book.locations.percentageFromCfi(currentCfi) ?? percent;
        updateProgressUi();
    }
})();
