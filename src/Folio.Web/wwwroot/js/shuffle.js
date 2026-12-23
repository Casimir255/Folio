// Shelf shuffle: picks a random unread book. When the books are on screen as spines, a light
// hops along the shelf and slows down before it settles on the pick, then a card offers to start reading.
(() => {
    const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
    const reduceMotion = matchMedia('(prefers-reduced-motion: reduce)').matches;
    const sleep = ms => new Promise(r => setTimeout(r, ms));
    let running = false;
    let lastPick = null;

    // Unread spines shown on this page, one per book. On the shelves overview only the user's own shelves count.
    function spineCandidates() {
        const scope = document.getElementById('shelf-list') ?? document;
        const seen = new Set();
        return [...scope.querySelectorAll('.bookcase .spine[data-status="Unread"]')].filter(s => {
            if (seen.has(s.dataset.id)) return false;
            seen.add(s.dataset.id);
            return true;
        });
    }

    async function apiCandidates() {
        const res = await fetch('/api/books?status=Unread', { headers: { Accept: 'application/json' } });
        if (!res.ok) return [];
        return (await res.json()).map(b => ({ id: b.id, title: b.title, authors: b.authors, series: b.seriesLabel, hasCover: b.hasCover }));
    }

    const fromSpine = s => ({ id: s.dataset.id, title: s.dataset.title, authors: s.dataset.authors, series: s.dataset.series, hasCover: s.dataset.hasCover === '1', spine: s });

    function pickIndex(n) {
        if (n === 1) return 0;
        // Avoid offering the same book twice in a row.
        let i;
        do { i = Math.floor(Math.random() * n); } while (lastPick !== null && n > 1 && i === lastPick);
        return i;
    }

    async function hop(spines, target) {
        if (reduceMotion || spines.length < 2) return;
        target.scrollIntoView({ block: 'center', behavior: 'smooth' });
        await sleep(300);
        const steps = Math.min(14, 6 + spines.length);
        let delay = 55;
        let prev = null;
        for (let k = 0; k < steps; k++) {
            const s = k === steps - 1 ? target : spines[Math.floor(Math.random() * spines.length)];
            prev?.classList.remove('shuffle-hit');
            s.classList.add('shuffle-hit');
            prev = s;
            await sleep(delay);
            delay *= 1.12;
        }
        prev?.classList.remove('shuffle-hit');
    }

    function dialog() {
        let d = document.getElementById('shuffle-dialog');
        if (d) return d;
        d = document.createElement('dialog');
        d.id = 'shuffle-dialog';
        d.className = 'folio-dialog shuffle-dialog';
        document.body.appendChild(d);
        d.addEventListener('click', e => { if (e.target === d) d.close(); });
        d.addEventListener('close', () => document.querySelectorAll('.spine.shuffle-picked').forEach(s => s.classList.remove('shuffle-picked')));
        return d;
    }

    function show(book, again) {
        const d = dialog();
        const cover = book.hasCover
            ? `<img src="/api/books/${esc(book.id)}/cover?size=small" alt="" />`
            : `<div class="shuffle-blank">${esc(book.title)}</div>`;
        d.innerHTML = `
            <div class="shuffle-card">
                <div class="shuffle-cover">${cover}</div>
                <div>
                    <div class="shuffle-kicker">🎲 Your next read</div>
                    <h2 class="h5 m-0">${esc(book.title)}</h2>
                    ${book.authors ? `<div class="text-muted">${esc(book.authors)}</div>` : ''}
                    ${book.series ? `<div class="book-series">${esc(book.series)}</div>` : ''}
                    <div class="d-flex flex-wrap gap-2 mt-3">
                        <a class="btn btn-primary" href="/read/${esc(book.id)}">Start reading</a>
                        <a class="btn btn-light" href="/books/${esc(book.id)}">Details</a>
                        <button class="btn btn-light" data-again>Shuffle again</button>
                    </div>
                </div>
            </div>`;
        d.querySelector('[data-again]').addEventListener('click', () => { d.close(); again(); });
        if (!d.open) d.showModal();
    }

    function nothing() {
        const d = dialog();
        d.innerHTML = `<h2 class="h5">Nothing left to shuffle</h2>
            <p class="text-muted">Every book here has been started or finished. Add some new ones, or try the shuffle on another shelf.</p>
            <div class="d-flex justify-content-end"><button class="btn btn-primary" data-ok>OK</button></div>`;
        d.querySelector('[data-ok]').addEventListener('click', () => d.close());
        d.showModal();
    }

    async function shuffle() {
        if (running) return;
        running = true;
        try {
            const spines = spineCandidates();
            if (spines.length) {
                const i = pickIndex(spines.length);
                lastPick = i;
                const target = spines[i];
                await hop(spines, target);
                target.classList.add('shuffle-picked');
                show(fromSpine(target), shuffle);
                return;
            }
            const books = await apiCandidates();
            if (!books.length) { nothing(); return; }
            const i = pickIndex(books.length);
            lastPick = i;
            show(books[i], shuffle);
        } finally {
            running = false;
        }
    }

    document.querySelectorAll('[data-shuffle], #shuffle-library').forEach(b => b.addEventListener('click', shuffle));
})();
