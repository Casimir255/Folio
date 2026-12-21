import * as pdfjs from '/lib/pdfjs/pdf.min.mjs';
pdfjs.GlobalWorkerOptions.workerSrc = '/lib/pdfjs/pdf.worker.min.mjs';

const bookId = document.body.dataset.bookId;
const viewer = document.getElementById('viewer');
let pdf, ctx, settings;
let page = 1;
let outline = [];
let renderToken = 0;

const parsePage = loc => {
    const m = /^page:(\d+)/.exec(loc || '');
    return m ? Math.min(pdf.numPages, Math.max(1, Number(m[1]))) : null;
};

async function render() {
    const token = ++renderToken;
    const p = await pdf.getPage(page);
    if (token !== renderToken) return;
    const base = p.getViewport({ scale: 1 });
    const availW = viewer.clientWidth - 24, availH = viewer.clientHeight - 24;
    let scale = settings.pdfFit === 'width' ? availW / base.width : Math.min(availW / base.width, availH / base.height);
    scale *= settings.pdfZoom / 100;
    const viewport = p.getViewport({ scale });
    const ratio = window.devicePixelRatio || 1;

    const wrap = document.createElement('div');
    wrap.className = 'pdf-page';
    wrap.style.width = `${Math.floor(viewport.width)}px`;
    wrap.style.height = `${Math.floor(viewport.height)}px`;
    const canvas = document.createElement('canvas');
    canvas.width = Math.floor(viewport.width * ratio);
    canvas.height = Math.floor(viewport.height * ratio);
    canvas.style.width = wrap.style.width;
    canvas.style.height = wrap.style.height;
    wrap.appendChild(canvas);
    const textDiv = document.createElement('div');
    textDiv.className = 'textLayer';
    textDiv.style.setProperty('--scale-factor', String(scale));
    wrap.appendChild(textDiv);

    await p.render({ canvasContext: canvas.getContext('2d'), viewport, transform: ratio !== 1 ? [ratio, 0, 0, ratio, 0, 0] : null }).promise;
    if (token !== renderToken) return;
    viewer.replaceChildren(wrap);
    viewer.scrollTop = 0;
    try {
        const layer = new pdfjs.TextLayer({ textContentSource: p.streamTextContent(), container: textDiv, viewport });
        await layer.render();
    } catch (e) { console.warn('No text layer', e); }

    ctx.relocated({
        location: `page:${page}`,
        percent: pdf.numPages > 1 ? (page - 1) / (pdf.numPages - 1) : 1,
        chapter: chapterFor(page) ?? `Page ${page} of ${pdf.numPages}`,
        excerpt: textDiv.textContent.trim().slice(0, 160) || null,
    });
}

function chapterFor(n) {
    let best = null;
    for (const item of outline) if (item.page && item.page <= n && (!best || item.page >= best.page)) best = item;
    return best ? best.label : null;
}

async function loadOutline() {
    const raw = await pdf.getOutline().catch(() => null);
    const out = [];
    async function walk(items, depth) {
        for (const item of items || []) {
            let target = null;
            try {
                const dest = typeof item.dest === 'string' ? await pdf.getDestination(item.dest) : item.dest;
                if (dest) target = (await pdf.getPageIndex(dest[0])) + 1;
            } catch { }
            out.push({ label: item.title.trim(), page: target, depth });
            await walk(item.items, depth + 1);
        }
    }
    await walk(raw, 0);
    outline = out;
}

const go = n => { if (n >= 1 && n <= pdf.numPages && n !== page) { page = n; return render(); } return Promise.resolve(); };

document.addEventListener('mouseup', e => {
    if (!viewer.contains(e.target)) return;
    setTimeout(() => {
        const sel = window.getSelection();
        const quote = sel?.toString().trim();
        if (!quote || !sel.rangeCount) return;
        const r = sel.getRangeAt(0).getBoundingClientRect();
        ctx.selected({ location: `page:${page}`, quote, chapter: chapterFor(page) ?? `Page ${page}`,
            percent: pdf.numPages > 1 ? (page - 1) / (pdf.numPages - 1) : 1, rect: r, autoDefine: e.detail === 2 });
    }, 10);
});

// While listen mode is open, tapping a line of text reads from there.
viewer.addEventListener('click', e => {
    if (!window.folioListen?.isOpen() || e.detail > 1) return;
    const sel = window.getSelection();
    if (sel && !sel.isCollapsed) return;
    const span = e.target.closest?.('.textLayer span');
    if (!span?.textContent.trim()) return;
    window.folioListen.startAt({ location: `page:${page}`, quote: span.textContent });
});

let resizeTimer;
window.addEventListener('resize', () => { clearTimeout(resizeTimer); resizeTimer = setTimeout(render, 150); });

// ---- listen mode: page text as speakable pieces ----
async function pageItems(n, maxLen) {
    const p = await pdf.getPage(n);
    const content = await p.getTextContent();
    let text = '';
    for (const item of content.items) {
        if (!('str' in item)) continue;
        text += item.str;
        // Join hyphenated line breaks; otherwise a line break is a space.
        if (item.hasEOL) text = /[A-Za-z]-$/.test(text) ? text.slice(0, -1) : text + ' ';
    }
    // The page as one paragraph: split into narration and dialogue, then sentence groups.
    const para = { text, segments: FolioSpeakers.segment(text) };
    FolioSpeakers.attribute([para]);
    return para.segments.flatMap(seg => FolioSpeechText.split(text.slice(seg.start, seg.end), maxLen)
        .map(piece => ({ text: piece.text, page: n, kind: seg.kind, speaker: seg.speaker ?? null, key: seg.key ?? null })));
}

async function pageText(n) {
    const content = await (await pdf.getPage(n)).getTextContent();
    return content.items.map(i => (i.str ?? '') + (i.hasEOL ? ' ' : '')).join('');
}

const speech = {
    async fromHere(maxLen) { return { items: await pageItems(page, maxLen), index: 0 }; },
    async nextSection(maxLen) {
        for (let n = page + 1; n <= pdf.numPages; n++) {
            const items = await pageItems(n, maxLen);
            if (items.length) { await go(n); return items; }
        }
        return null;
    },
    async at(location, maxLen, quote) {
        const n = parsePage(location) ?? page;
        if (n !== page) await go(n);
        const items = await pageItems(n, maxLen);
        const norm = t => t.replace(/\s+/g, ' ').trim().toLowerCase();
        const needle = norm(quote ?? '').slice(0, 30);
        const index = needle ? items.findIndex(it => norm(it.text).includes(needle)) : 0;
        return { items, index: Math.max(0, index) };
    },
    async scanSpeakers(onProgress) {
        const tally = new Map();
        for (let n = 1; n <= pdf.numPages; n++) {
            const text = await pageText(n);
            const para = { text, segments: FolioSpeakers.segment(text) };
            FolioSpeakers.tally(FolioSpeakers.attribute([para]), tally);
            onProgress?.(n / pdf.numPages);
        }
        return tally;
    },
    isVisible: item => item.page === page,
    async show(item) { if (item.page !== page) await go(item.page); },
    followAlong() { return false; },
    clear() { },
    language: () => null,
};

FolioReader.start({
    speech,
    recapSpot: () => ({ href: `page:${page}`, offset: 0, quote: null }),
    async open(c) {
        ctx = c;
        settings = c.settings;
        const res = await folio.api(`/api/books/${bookId}/file`);
        if (!res.ok) throw new Error(`Server answered ${res.status}`);
        pdf = await pdfjs.getDocument({ data: await res.arrayBuffer() }).promise;
        await loadOutline();
        page = parsePage(c.at) ?? parsePage(c.saved?.location) ?? 1;
        await render();
        FolioReader.scrubberReady();
    },
    goTo: loc => go(parsePage(loc) ?? page),
    next: () => go(page + 1),
    prev: () => go(page - 1),
    toc: async () => outline.filter(o => o.page).map(o => ({ label: o.label, location: `page:${o.page}`, depth: o.depth })),
    applySettings: (s) => { settings = s; render(); },
    percentToLocation: p => `page:${Math.round(p * (pdf.numPages - 1)) + 1}`,
    searchHit: hit => go(parsePage(hit.href) ?? page),
    inView: loc => parsePage(loc) === page,
    clearSelection: () => window.getSelection()?.removeAllRanges(),
});
