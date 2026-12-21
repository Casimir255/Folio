(() => {
    const bookId = document.body.dataset.bookId;
    const viewer = document.getElementById('viewer');
    let ctx, settings, count = 0, page = 1;
    const cache = new Map();

    const url = n => `/api/books/${bookId}/pages/${n}`;
    const parsePage = loc => { const m = /^page:(\d+)/.exec(loc || ''); return m ? Math.min(count, Math.max(1, Number(m[1]))) : null; };
    const step = () => settings.cbzSpread === 'double' ? 2 : 1;

    function preload(n) {
        if (n < 1 || n > count || cache.has(n)) return;
        const img = new Image();
        img.src = url(n);
        cache.set(n, img);
    }

    function render() {
        viewer.className = `viewer cbz fit-${settings.cbzFit} dir-${settings.cbzDir}`;
        const pages = [page];
        // In two-page mode the cover stands alone, then pages pair up 2-3, 4-5, …
        if (settings.cbzSpread === 'double' && page > 1 && page < count) pages.push(page + 1);
        viewer.replaceChildren(...pages.map(n => {
            const img = document.createElement('img');
            img.src = url(n);
            img.alt = `Page ${n}`;
            img.draggable = false;
            return img;
        }));
        viewer.scrollTop = 0;
        for (let i = 1; i <= 3; i++) preload(page + pages.length - 1 + i);
        const last = pages[pages.length - 1];
        ctx.relocated({
            location: `page:${page}`,
            percent: count > 1 ? (last - 1) / (count - 1) : 1,
            chapter: pages.length > 1 ? `Pages ${page}–${last} of ${count}` : `Page ${page} of ${count}`,
            excerpt: null,
        });
    }

    function go(n) {
        n = Math.min(count, Math.max(1, n));
        if (settings.cbzSpread === 'double' && n > 1 && n % 2 === 1) n -= 1; // keep spreads aligned on even pages
        if (n !== page) { page = n; render(); }
    }
    const forward = () => go(page === 1 ? 2 : page + step());
    const back = () => go(page - step());

    // "next" is the right-hand page turn; in manga mode that goes back.
    const right = () => settings.cbzDir === 'rtl' ? back() : forward();
    const left = () => settings.cbzDir === 'rtl' ? forward() : back();

    let x0 = null;
    viewer.addEventListener('touchstart', e => { x0 = e.changedTouches[0].screenX; }, { passive: true });
    viewer.addEventListener('touchend', e => {
        if (x0 === null) return;
        const dx = e.changedTouches[0].screenX - x0;
        if (Math.abs(dx) > 50) ((dx < 0) !== (settings.cbzDir === 'rtl') ? forward : back)();
        x0 = null;
    }, { passive: true });

    FolioReader.start({
        async open(c) {
            ctx = c;
            settings = c.settings;
            const res = await folio.api(`/api/books/${bookId}/pages`);
            if (!res.ok) throw new Error(`Server answered ${res.status}`);
            count = (await res.json()).count;
            page = parsePage(c.at) ?? parsePage(c.saved?.location) ?? 1;
            render();
            FolioReader.scrubberReady();
        },
        goTo: loc => go(parsePage(loc) ?? page),
        next: right,
        prev: left,
        toc: async () => [],
        applySettings: (s) => { settings = s; go(page); render(); },
        percentToLocation: p => `page:${Math.round(p * (count - 1)) + 1}`,
        searchHit: () => { },
        inView: loc => { const n = parsePage(loc); return n === page || (settings.cbzSpread === 'double' && n === page + 1); },
    });
})();
