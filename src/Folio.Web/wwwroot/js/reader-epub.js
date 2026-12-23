(async () => {
    const bookId = document.body.dataset.bookId;
    const locationsKey = `folio.locations.${bookId}`;
    const fills = { yellow: '#f7d64a', green: '#7fd17a', blue: '#7ab6f0', pink: '#f59ac0', purple: '#b694f2' };
    const themes = {
        light: { bg: '#fbfaf7', fg: '#1d1d1f', link: '#2b5fab' },
        sepia: { bg: '#f4ecd8', fg: '#3b2f22', link: '#7a4b1f' },
        dark:  { bg: '#16181c', fg: '#d6d3cc', link: '#8fb4ff' },
        black: { bg: '#000000', fg: '#b9b6b0', link: '#8fb4ff' },
    };
    const themeOf = s => s.theme === 'custom' ? { bg: s.customBg, fg: s.customFg, link: s.customLink } : themes[s.theme] ?? themes.light;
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
            spread: settings.columns === 'one' ? 'none' : 'auto', minSpreadWidth: 1000,
            allowScriptedContent: false,
        });
        apply(settings);
        rendition.on('relocated', onRelocated);
        rendition.on('keyup', ctx.onKey);
        rendition.on('selected', onSelected);
        rendition.on('click', () => { /* tapping the page closes panels via shell mousedown */ });
        rendition.hooks.content.register(contents => {
            markText(contents.document);
            style(contents.document);
            window.folioLook?.attach(contents);
            // Double-click a word to look it up; also forward mousedown so popups close.
            contents.document.addEventListener('mousedown', () => document.dispatchEvent(new MouseEvent('mousedown')));
            contents.document.addEventListener('dblclick', () => { wordLookup = true; });
            // While listen mode is open, tapping a sentence reads from there.
            contents.document.addEventListener('click', e => {
                if (!window.folioListen?.isOpen() || e.detail > 1) return;
                if (e.target.closest?.('a[href]')) return;
                const sel = contents.window.getSelection();
                if (sel && !sel.isCollapsed) return;
                const doc = contents.document;
                let range = null;
                if (doc.caretRangeFromPoint) range = doc.caretRangeFromPoint(e.clientX, e.clientY);
                else if (doc.caretPositionFromPoint) {
                    const p = doc.caretPositionFromPoint(e.clientX, e.clientY);
                    if (p) { range = doc.createRange(); range.setStart(p.offsetNode, p.offset); }
                }
                if (!range) return;
                range.collapse(true);
                try { window.folioListen.startAt({ location: contents.cfiFromRange(range) }); } catch (err) { console.warn(err); }
            });
        });
        for (const id of drawn.keys()) drawn.delete(id);
    }

    // Our own style sheet goes into every chapter, after the book's. Setting sizes and fonts on the body alone
    // loses to books that style each paragraph.
    const TEXT = 'p, li, dd, dt, blockquote, div, td';
    /** Marks the running text, so centred lines (titles, "* * *", verse) keep the place the book gave them. */
    function markText(doc) {
        for (const el of doc.querySelectorAll(TEXT)) {
            const cs = doc.defaultView.getComputedStyle(el);
            if (['start', 'left', 'justify', '-webkit-auto'].includes(cs.textAlign)) el.setAttribute('data-folio-text', '');
        }
    }
    function css(s) {
        const t = themeOf(s), out = [
            `html, body { background: ${t.bg} !important; color: ${t.fg} !important; }`,
            `a, a:link, a:visited { color: ${t.link} !important; }`,
            '::selection { background: rgba(232,168,124,.45); }',
            `body, [data-folio-text] { line-height: ${s.lineHeight} !important; }`,
        ];
        const own = window.folioLook?.fontFor(s.family);
        const family = own ? `"${own.family}", Georgia, serif` : families[s.family];
        if (own) out.push(`@font-face { font-family: "${own.family}"; src: url("${own.url}"); font-display: swap; }`);
        if (family) out.push(`body, :is(p, div, span, li, dd, dt, td, th, blockquote, a, em, i, strong, b, q, cite, small, h1, h2, h3, h4, h5, h6):not(pre *, code *, svg *) { font-family: ${family} !important; }`);
        if (s.align !== 'book') out.push(`[data-folio-text] { text-align: ${s.align} !important; ${s.align === 'justify' ? '-webkit-hyphens: auto; hyphens: auto;' : ''} }`);
        if (s.paragraphs === 'indented') out.push('p[data-folio-text] { margin-top: 0 !important; margin-bottom: 0 !important; text-indent: 1.5em !important; }');
        if (s.paragraphs === 'spaced') out.push('p[data-folio-text] { margin-top: 0 !important; margin-bottom: .9em !important; text-indent: 0 !important; }');
        if (Number(s.letterSpacing)) out.push(`[data-folio-text] { letter-spacing: ${s.letterSpacing / 100}em !important; word-spacing: ${s.letterSpacing / 50}em !important; }`);
        return out.join('\n');
    }
    function style(doc) {
        let el = doc.getElementById('folio-style');
        if (!el) {
            el = doc.createElement('style');
            el.id = 'folio-style';
            (doc.head ?? doc.documentElement).append(el);
        }
        el.textContent = css(settings);
        // Hyphenation only works when the page says what language it is in.
        const lang = book.packaging?.metadata?.language;
        if (lang && !doc.documentElement.lang) doc.documentElement.lang = lang;
    }

    // Changes the look only: nothing moves, so the page doesn't have to be laid out again.
    const COLORS = ['theme', 'customBg', 'customFg', 'customLink', 'tapZones', 'ruler'];
    // The spot to come back to while settings are being tried out. Taking the top of the page anew after every
    // change would slip back up to a page each time; this one holds until the reader turns the page.
    let held = null, reopenTimer;
    function apply(s, key) {
        if (key) held ??= anchor ?? location;
        const keep = held;
        if (['flow', 'columns', 'margin', 'several'].includes(key)) {
            // Several taps on + in a row open the book again once.
            clearTimeout(reopenTimer);
            reopenTimer = setTimeout(async () => {
                createRendition();
                try { await rendition.display(keep || undefined); if (keep) await settleAt(keep); } catch (e) { console.warn(e); }
                redrawHighlights();
            }, 200);
            return;
        }
        rendition.themes.fontSize(`${s.fontSize}%`);
        for (const c of rendition.getContents()) style(c.document);
        // Bigger text or wider lines move everything along: find the spot again.
        if (key && !COLORS.includes(key) && keep) {
            for (const c of rendition.getContents()) c.expand?.();
            settleAt(keep);
        }
    }

    async function settleAt(cfi) {
        const shows = () => {
            const at = rendition.currentLocation();
            if (!at?.start || !at?.end) return false;
            const c = new ePub.CFI();
            return c.compare(at.start.cfi, cfi) <= 0 && c.compare(cfi, at.end.cfi) <= 0;
        };
        for (let i = 0; i < 3; i++) {
            try { await rendition.getContents()[0]?.document.fonts?.ready; } catch { }
            await new Promise(r => setTimeout(r, 250));
            if (shows()) return;
            try { await rendition.display(cfi); } catch { return; }
        }
    }

    // The spot that must stay on screen when the page is laid out again (the listen bar opening or
    // closing, a rotated phone, a resized window): the top of the page, or the sentence being read.
    // epub.js on its own falls back to the first page of the chapter.
    let anchor = null, relayout = 0, relayoutTimer;
    window.addEventListener('resize', () => {
        if (!rendition || !anchor) return;
        relayout++;
        clearTimeout(relayoutTimer);
        const keep = held ?? anchor;
        relayoutTimer = setTimeout(async () => {
            try {
                const at = rendition.currentLocation();
                const c = new ePub.CFI();
                const shown = at?.start && at?.end && c.compare(at.start.cfi, keep) <= 0 && c.compare(keep, at.end.cfi) <= 0;
                if (!shown) await rendition.display(keep);
            } catch { }
            finally { relayout = 0; anchor = keep; }
        }, 450);
    });

    function onRelocated(loc) {
        lastLoc = loc;
        if (!relayout) anchor = loc.start.cfi;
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
        held = null;
        const hit = await findInSection(href, q).catch(() => null);
        if (hit) {
            await rendition.display(hit.cfi);
            rendition.annotations.highlight(hit.cfi, {}, () => {}, 'search-hit', { fill: '#ff9d3b', 'fill-opacity': '0.45' });
            setTimeout(() => { try { rendition.annotations.remove(hit.cfi, 'highlight'); } catch { } }, 4000);
        } else {
            await rendition.display(href);
        }
    }


    // ---- listen mode: the text of the shown section as speakable pieces ----
    const speakingStyle = { fill: '#5b9bd5', 'fill-opacity': '0.28', 'mix-blend-mode': 'multiply' };
    let speakingCfi = null;

    function contentsFor(index) {
        const all = rendition.getContents();
        return all.find(c => c.sectionIndex === index) ?? null;
    }

    // Text nodes grouped into paragraphs by their nearest block-level element, so books that use
    // <div> for paragraphs work as well as ones that use <p>.
    // A section that isn't on screen (read ahead for listening) has no styles to ask: its tags are gone by instead.
    const INLINE_TAGS = new Set(['a', 'abbr', 'b', 'bdi', 'bdo', 'big', 'br', 'cite', 'code', 'del', 'dfn', 'em', 'font', 'i', 'img', 'ins', 'kbd', 'mark', 'q',
        'rp', 'rt', 'ruby', 's', 'samp', 'small', 'span', 'strong', 'sub', 'sup', 'time', 'tt', 'u', 'var', 'wbr']);
    function paragraphs(doc) {
        const win = doc.defaultView;
        const body = doc.body ?? doc.querySelector('body');
        const blockCache = new Map();
        const isBlock = el => {
            if (blockCache.has(el)) return blockCache.get(el);
            const d = win ? win.getComputedStyle(el).display : INLINE_TAGS.has(el.localName) ? 'inline' : 'block';
            const block = !(d === 'inline' || d.startsWith('inline') || d === 'contents' || d === 'ruby' || d.startsWith('ruby'));
            blockCache.set(el, block);
            return block;
        };
        const blockOf = node => {
            for (let el = node.parentElement; el && el !== body; el = el.parentElement) if (isBlock(el)) return el;
            return body;
        };
        const walker = doc.createTreeWalker(body, NodeFilter.SHOW_TEXT, {
            acceptNode: n => {
                const p = n.parentElement;
                if (!p || p.closest('script, style, rt, rp, [hidden], [aria-hidden="true"]')) return NodeFilter.FILTER_REJECT;
                return n.nodeValue.trim() || /\s/.test(n.nodeValue) ? NodeFilter.FILTER_ACCEPT : NodeFilter.FILTER_REJECT;
            },
        });
        // Italic or bold text, for the "Styled text" listening setting. Headings don't count as bold.
        const styleCache = new Map();
        const styleOf = el => {
            if (styleCache.has(el)) return styleCache.get(el);
            let style = null;
            if (!el.closest('h1, h2, h3, h4, h5, h6, th, figcaption')) {
                const cs = win ? win.getComputedStyle(el) : { fontStyle: el.closest('i, em, cite') ? 'italic' : '', fontWeight: el.closest('b, strong') ? 700 : 400 };
                if (cs.fontStyle === 'italic' || cs.fontStyle === 'oblique') style = 'italic';
                else if (Number(cs.fontWeight) >= 600) style = 'bold';
            }
            styleCache.set(el, style);
            return style;
        };
        const out = [];
        let cur = null;
        for (let n = walker.nextNode(); n; n = walker.nextNode()) {
            const block = blockOf(n);
            if (!cur || cur.block !== block) { cur = { block, nodes: [], text: '' }; out.push(cur); }
            cur.nodes.push({ node: n, at: cur.text.length, style: styleOf(n.parentElement) });
            cur.text += n.nodeValue;
        }
        return out.filter(p => /[\p{L}\p{N}]/u.test(p.text));
    }

    function rangeFor(doc, para, start, end) {
        const pos = offset => {
            let i = para.nodes.length - 1;
            while (i > 0 && para.nodes[i].at > offset) i--;
            const { node, at } = para.nodes[i];
            return [node, Math.min(node.nodeValue.length, Math.max(0, offset - at))];
        };
        const r = doc.createRange();
        r.setStart(...pos(start));
        r.setEnd(...pos(end));
        return r;
    }

    // Long italic or bold runs inside [start, end) of a paragraph: [{ start, end, style }] covering it all.
    // A word or two of emphasis stays with the sentence around it (splitting it out sounds choppy).
    const MIN_STYLED = 16;
    function styleRuns(para, start, end) {
        const runs = [];
        para.nodes.forEach((n, i) => {
            const a = Math.max(start, n.at), b = Math.min(end, i + 1 < para.nodes.length ? para.nodes[i + 1].at : para.text.length);
            if (a >= b) return;
            const style = n.style ?? null, last = runs.at(-1);
            if (last && (last.style === style || !para.text.slice(a, b).trim())) last.end = b;
            else runs.push({ start: a, end: b, style });
        });
        // Fold short styled runs (and the gaps between them) back into plain text.
        for (const r of runs) {
            const t = para.text.slice(r.start, r.end);
            if (r.style && (t.trim().length < MIN_STYLED || t.trim().split(/\s+/).length < 3)) r.style = null;
        }
        const merged = [];
        for (const r of runs) {
            const last = merged.at(-1);
            if (last && last.style === r.style) last.end = r.end; else merged.push({ ...r });
        }
        // Punctuation and spaces at the edge of a styled run belong to the plain text after it.
        return merged.length ? merged : [{ start, end, style: null }];
    }

    // Pieces to speak: each paragraph is split into narration and dialogue (so a character's lines
    // can have their own voice), then by italic/bold runs, then into sentence groups.
    function sectionItems(contents, maxLen) {
        const doc = contents.document;
        const paras = paragraphs(doc).map(p => ({ ...p, segments: FolioSpeakers.segment(p.text) }));
        FolioSpeakers.attribute(paras);
        const items = [];
        let previousKey = '';   // the quote before this one in the chapter: tells apart the "Yes." of different people
        for (const para of paras) {
            for (const seg of para.segments) {
              const contextKey = seg.kind === 'quote' && seg.key != null ? `${seg.key}~${previousKey}` : null;
              if (contextKey != null) previousKey = seg.key;
              for (const run of styleRuns(para, seg.start, seg.end)) {
                const runText = para.text.slice(run.start, run.end);
                if (!/[\p{L}\p{N}]/u.test(runText)) continue;
                for (const piece of FolioSpeechText.split(runText, maxLen)) {
                    try {
                        const range = rangeFor(doc, para, run.start + piece.start, run.start + piece.end);
                        const startRange = range.cloneRange(); startRange.collapse(true);
                        const endRange = range.cloneRange(); endRange.collapse(false);
                        items.push({
                            text: piece.text,
                            kind: seg.kind, speaker: seg.speaker ?? null, via: seg.via ?? null, key: seg.key ?? null, contextKey, style: run.style,
                            cfi: contents.cfiFromRange(range),
                            startCfi: contents.cfiFromRange(startRange),
                            endCfi: contents.cfiFromRange(endRange),
                            section: contents.sectionIndex,
                        });
                    } catch (e) { console.warn('Skipped a passage', e); }
                }
              }
            }
        }
        return items;
    }

    const visible = cfiStr => {
        if (!lastLoc) return false;
        try { return cfi.compare(cfiStr, lastLoc.start.cfi) >= 0 && cfi.compare(cfiStr, lastLoc.end.cfi) <= 0; } catch { return false; }
    };

    const speech = {
        // Pieces of the section on screen, starting with the one at the top of the page.
        async fromHere(maxLen) {
            // Right after a resize epub.js is still laying the section out again; wait for it.
            let contents = null;
            for (let i = 0; i < 20; i++) {
                contents = contentsFor(lastLoc?.start.index);
                if (contents?.document?.body) break;
                await new Promise(r => setTimeout(r, 150));
            }
            if (!contents) return { items: [], index: 0 };
            const items = sectionItems(contents, maxLen);
            const start = lastLoc?.start.cfi;
            let index = start ? items.findIndex(it => { try { return cfi.compare(it.endCfi, start) > 0; } catch { return false; } }) : 0;
            if (index < 0) index = 0;
            return { items, index };
        },
        // Opens the next section that has text and returns its pieces; null at the end of the book.
        async nextSection(maxLen) {
            let index = (lastLoc?.start.index ?? -1) + 1;
            for (let tries = 0; tries < 20; tries++, index++) {
                const section = book.spine.get(index);
                if (!section) return null;
                await rendition.display(section.href);
                const contents = contentsFor(section.index);
                const items = contents ? sectionItems(contents, maxLen) : [];
                if (items.length) return items;
            }
            return null;
        },
        // The pieces the next section with text will have, without opening it: listening fetches the sound of its
        // first lines while the last lines of this one play, so a new chapter starts without a wait.
        async peekNext(maxLen) {
            let index = (lastLoc?.start.index ?? -1) + 1;
            for (let tries = 0; tries < 5; tries++, index++) {
                const section = book.spine.get(index);
                if (!section) return null;
                try {
                    await section.load(book.load.bind(book));
                    const doc = section.document;
                    if (!(doc?.body ?? doc?.querySelector('body'))) continue;
                    const items = sectionItems({ document: doc, sectionIndex: section.index, cfiFromRange: () => null }, maxLen);
                    if (items.length) return items;
                } catch { return null; }
            }
            return null;
        },
        // Pieces of the section holding this location (a tapped spot or a selection), starting there.
        async at(location, maxLen) {
            let spinePos;
            try { spinePos = new ePub.CFI(location).spinePos; } catch { return speech.fromHere(maxLen); }
            let contents = contentsFor(spinePos);
            if (!contents) { await rendition.display(location); contents = contentsFor(spinePos); }
            if (!contents) return { items: [], index: 0 };
            const items = sectionItems(contents, maxLen);
            let index = items.findIndex(it => { try { return cfi.compare(it.endCfi, location) > 0; } catch { return false; } });
            return { items, index: Math.max(0, index) };
        },
        // Every speaker in the book with how many lines they have, for the cast list.
        scanSpeakers: onProgress => FolioSpeakers.scanEpub(book, onProgress),
        isVisible: item => visible(item.startCfi) || visible(item.endCfi),
        async show(item) {
            if (!speech.isVisible(item)) await rendition.display(item.startCfi);
            anchor = item.startCfi;
            held = null;
            speech.clear();
            try {
                rendition.annotations.highlight(item.cfi, {}, () => { }, 'speaking', speakingStyle);
                speakingCfi = item.cfi;
            } catch { }
        },
        // A long passage that runs onto the next page: turn once the voice is far enough through it.
        // Returns true when it turned the page.
        followAlong(item, fraction) {
            if (settings.flow !== 'paginated' || !lastLoc || fraction < 0.6) return false;
            if (!visible(item.startCfi) || visible(item.endCfi)) return false;
            try {
                if (cfi.compare(item.endCfi, lastLoc.end.cfi) > 0) { rendition.next(); return true; }
            } catch { }
            return false;
        },
        clear() {
            if (speakingCfi) { try { rendition.annotations.remove(speakingCfi, 'highlight'); } catch { } speakingCfi = null; }
        },
        language: () => book.packaging?.metadata?.language || null,
    };

    // Where the reader is, for "Previously on…": the chapter file, how far into its text, and the words just before.
    function recapSpot() {
        const loc = rendition.currentLocation();
        const start = loc?.start;
        if (!start) return null;
        const norm = t => t.replace(/\s+/g, ' ');
        try {
            const contents = rendition.getContents().find(c => c.sectionIndex === start.index) ?? rendition.getContents()[0];
            const doc = contents.document;
            const at = contents.range(start.cfi);
            const before = doc.createRange();
            before.setStart(doc.body, 0);
            before.setEnd(at.startContainer, at.startOffset);
            const text = norm(before.toString()).trimStart();
            return { href: start.href, offset: text.length, quote: text.slice(-80).trim() || null };
        } catch {
            return { href: start.href, offset: 0, quote: null };
        }
    }

    const adapter = {
        speech,
        recapSpot,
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
            // epub.js can land on the chapter's first page when the page reflows right after opening
            // (fonts and theme loading), so check and go to the saved spot again if needed.
            if (start?.startsWith('epubcfi(')) { await settleAt(start); anchor = start; }

            // Locations give real percentages; cache them because they take a moment on long books.
            (async () => {
                // This device's copy first, then the server's (worked out once by whichever device opened the
                // book first), and only then read the whole book here.
                const keep = saved => { try { localStorage.setItem(locationsKey, saved); } catch { } };
                let saved = localStorage.getItem(locationsKey);
                if (!saved) {
                    try {
                        const res = await folio.api(`/api/books/${bookId}/locations`);
                        if (res.ok) { saved = await res.text(); keep(saved); }
                    } catch { }
                }
                if (saved) book.locations.load(saved);
                else {
                    await book.locations.generate(1200);
                    saved = book.locations.save();
                    keep(saved);
                    folio.api(`/api/books/${bookId}/locations`, { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: saved }).catch(() => { });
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
                if (Math.abs(dx) > 50) (dx < 0 ? adapter.next() : adapter.prev());
                x0 = null;
            });
        },
        goTo: loc => { held = null; return rendition.display(loc); },
        next: () => { held = null; return rendition.next(); },
        prev: () => { held = null; return rendition.prev(); },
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
