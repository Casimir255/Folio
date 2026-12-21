(async () => {
    const bookId = document.body.dataset.bookId;
    const locationsKey = `folio.locations.${bookId}`;
    const fills = { yellow: '#f7d64a', green: '#7fd17a', blue: '#7ab6f0', pink: '#f59ac0', purple: '#b694f2' };
    const themes = {
        light: { bg: '#fbfaf7', fg: '#1d1d1f', link: '#2b5fab' },
        sepia: { bg: '#f4ecd8', fg: '#3b2f22', link: '#7a4b1f' },
        dark:  { bg: '#16181c', fg: '#d6d3cc', link: '#8fb4ff' },
    };
    const families = {
        publisher: null,
        serif: 'Georgia, "Iowan Old Style", "Times New Roman", serif',
        sans: 'system-ui, -apple-system, "Segoe UI", Roboto, sans-serif',
        dyslexic: 'Verdana, "Trebuchet MS", Tahoma, sans-serif',
    };
    const cfi = new ePub.CFI();

    let book, rendition, ctx, settings;
    let location = null;   // current start CFI
    let lastLoc = null;    // last relocated event
    let percent = 0;
    let tocItems = [];
    const drawn = new Map(); // annotation id -> cfi range

    function chapterFor(href) {
        const base = href?.split('#')[0];
        let best = null;
        for (const item of tocItems) {
            const h = item.href.split('#')[0];
            if (base && (h.endsWith(base) || base.endsWith(h))) { best = item; break; }
        }
        return best?.label ?? null;
    }

    function createRendition() {
        if (rendition) rendition.destroy();
        document.getElementById('viewer').innerHTML = '';
        document.body.classList.toggle('flow-scroll', settings.flow !== 'paginated');
        rendition = book.renderTo('viewer', {
            width: '100%', height: '100%',
            flow: settings.flow,
            manager: settings.flow === 'paginated' ? 'default' : 'continuous',
            spread: 'auto', minSpreadWidth: 1000,
            allowScriptedContent: false,
        });
        for (const [name, t] of Object.entries(themes)) {
            rendition.themes.register(name, {
                'html, body': { background: `${t.bg} !important`, color: `${t.fg} !important` },
                'a, a:link, a:visited': { color: `${t.link} !important` },
                '::selection': { background: 'rgba(232,168,124,.45)' },
            });
        }
        apply(settings);
        rendition.on('relocated', onRelocated);
        rendition.on('keyup', ctx.onKey);
        rendition.on('selected', onSelected);
        rendition.on('click', () => { /* tapping the page closes panels via shell mousedown */ });
        rendition.hooks.content.register(contents => {
            // Double-click a word to look it up; also forward mousedown so popups close.
            contents.document.addEventListener('mousedown', () => document.dispatchEvent(new MouseEvent('mousedown')));
            contents.document.addEventListener('dblclick', () => { wordLookup = true; });
        });
        for (const id of drawn.keys()) drawn.delete(id);
    }

    function apply(s, key) {
        if (key === 'flow') {
            createRendition();
            rendition.display(location || undefined).then(redrawHighlights);
            return;
        }
        rendition.themes.select(s.theme);
        rendition.themes.fontSize(`${s.fontSize}%`);
        const family = families[s.family];
        rendition.themes.override('font-family', family ?? '', !!family);
        rendition.themes.override('line-height', s.lineHeight, true);
    }

    function onRelocated(loc) {
        lastLoc = loc;
        location = loc.start.cfi;
        if (book.locations.length()) percent = book.locations.percentageFromCfi(location) ?? percent;
        if (loc.atEnd) percent = 1;
        ctx.relocated({ location, percent, chapter: chapterFor(loc.start.href), excerpt: excerptAt(loc) });
    }

    function excerptAt(loc) {
        try {
            const range = rendition.getRange(loc.start.cfi);
            const node = range?.startContainer;
            const text = (node?.textContent || node?.parentElement?.textContent || '').trim();
            return text.slice(range.startOffset ?? 0).trim().slice(0, 160) || null;
        } catch { return null; }
    }

    let wordLookup = false;
    function onSelected(cfiRange, contents) {
        const range = rendition.getRange(cfiRange);
        const quote = range?.toString().trim();
        if (!quote) return;
        const r = range.getBoundingClientRect();
        const frame = contents.document.defaultView.frameElement.getBoundingClientRect();
        const rect = { left: r.left + frame.left, top: r.top + frame.top, width: r.width, height: r.height, bottom: r.bottom + frame.top };
        const p = book.locations.length() ? book.locations.percentageFromCfi(cfiRange) ?? percent : percent;
        ctx.selected({ location: cfiRange, quote, chapter: chapterFor(lastLoc?.start.href), percent: p, rect, autoDefine: wordLookup });
        wordLookup = false;
    }

    function drawHighlight(a) {
        if (!a.location.startsWith('epubcfi(')) return;
        removeHighlight(a);
        try {
            rendition.annotations.highlight(a.location, { id: a.id }, e => {
                const r = e.target.getBoundingClientRect();
                const frameTop = document.getElementById('viewer').getBoundingClientRect().top;
                ctx.highlightClicked(a.id, { left: r.left, top: r.top, width: r.width, height: r.height, bottom: r.bottom });
            }, `hl-${a.color}`, { fill: fills[a.color] ?? fills.yellow, 'fill-opacity': '0.35', 'mix-blend-mode': 'multiply' });
            drawn.set(a.id, a.location);
        } catch (e) { console.warn('Could not draw highlight', e); }
    }

    function removeHighlight(a) {
        const loc = drawn.get(a.id);
        if (loc) { try { rendition.annotations.remove(loc, 'highlight'); } catch { } drawn.delete(a.id); }
    }

    let allAnnotations = [];
    function redrawHighlights() { for (const a of allAnnotations) drawHighlight(a); }

    function inView(loc) {
        if (!lastLoc || !loc?.startsWith('epubcfi(')) return false;
        try {
            return cfi.compare(loc, lastLoc.start.cfi) >= 0 && cfi.compare(loc, lastLoc.end.cfi) <= 0;
        } catch { return false; }
    }

    async function findInSection(href, q) {
        const section = book.spine.get(href);
        if (!section) return null;
        await section.load(book.load.bind(book));
        const words = q.replace(/"/g, '').trim();
        let results = section.find(words);
        if (!results.length) results = section.find(words.split(/\s+/)[0]);
        section.unload();
        return results[0] ?? null;
    }

    async function goToSearch(href, q) {
        const hit = await findInSection(href, q).catch(() => null);
        if (hit) {
            await rendition.display(hit.cfi);
            rendition.annotations.highlight(hit.cfi, {}, () => {}, 'search-hit', { fill: '#ff9d3b', 'fill-opacity': '0.45' });
            setTimeout(() => { try { rendition.annotations.remove(hit.cfi, 'highlight'); } catch { } }, 4000);
        } else {
            await rendition.display(href);
        }
    }

    const adapter = {
        async open(c) {
            ctx = c;
            settings = c.settings;
            const res = await folio.api(`/api/books/${bookId}/file`);
            if (!res.ok) throw new Error(`Server answered ${res.status}`);
            book = ePub(await res.arrayBuffer());
            await book.ready;
            const nav = await book.loaded.navigation;
            const flatten = (items, depth = 0) => items.flatMap(i => [{ label: i.label.trim(), href: i.href, depth }, ...flatten(i.subitems || [], depth + 1)]);
            tocItems = flatten(nav.toc);

            createRendition();
            const start = c.at && !c.at.startsWith('page:') ? c.at : c.saved?.location;
            percent = c.saved?.percent ?? 0;
            try {
                if (c.at && c.q && !c.at.startsWith('epubcfi(')) await goToSearch(c.at, c.q);
                else await rendition.display(start || undefined);
            } catch {
                await rendition.display();
            }

            // Locations give real percentages; cache them because they take a moment on long books.
            (async () => {
                const cached = localStorage.getItem(locationsKey);
                if (cached) book.locations.load(cached);
                else {
                    await book.locations.generate(1200);
                    try { localStorage.setItem(locationsKey, book.locations.save()); } catch { }
                }
                FolioReader.scrubberReady();
                if (lastLoc) onRelocated(lastLoc);
            })();

            // Swipe to turn pages on touch screens.
            let x0 = null;
            rendition.on('touchstart', e => { x0 = e.changedTouches[0].screenX; });
            rendition.on('touchend', e => {
                if (x0 === null || settings.flow !== 'paginated') return;
                const dx = e.changedTouches[0].screenX - x0;
                if (Math.abs(dx) > 50) (dx < 0 ? rendition.next() : rendition.prev());
                x0 = null;
            });
        },
        goTo: loc => rendition.display(loc),
        next: () => rendition.next(),
        prev: () => rendition.prev(),
        toc: async () => tocItems.map(i => ({ label: i.label, location: i.href, depth: i.depth })),
        applySettings: (s, key) => { settings = s; apply(s, key); },
        percentToLocation: p => book.locations.length() ? book.locations.cfiFromPercentage(p) : null,
        searchHit: (hit, q) => goToSearch(hit.href, q),
        inView,
        drawHighlight: a => { if (!allAnnotations.some(x => x.id === a.id)) allAnnotations.push(a); else allAnnotations = allAnnotations.map(x => x.id === a.id ? a : x); drawHighlight(a); },
        removeHighlight: a => { allAnnotations = allAnnotations.filter(x => x.id !== a.id); removeHighlight(a); },
        clearSelection: () => rendition.getContents().forEach(c => c.window.getSelection()?.removeAllRanges()),
    };

    FolioReader.start(adapter);
})();
