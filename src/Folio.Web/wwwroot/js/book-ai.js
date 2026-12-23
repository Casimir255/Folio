// The book page's local-AI extras: "More like this" (from the embedding model).
(() => {
    const bookId = document.querySelector('.details')?.dataset.book;
    if (!bookId) return;
    const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };

    async function moreLikeThis() {
        const section = document.getElementById('more-like'), row = document.getElementById('more-like-row');
        if (!section) return;
        const res = await folio.api(`/api/books/${bookId}/similar?take=8`).catch(() => null);
        if (!res?.ok) return;
        const d = await res.json();
        if (!d.ready) return;
        if (d.pending) {
            section.hidden = false;
            row.replaceChildren(el('p', 'small text-muted', 'Folio is reading this book to find others like it. Check back in a minute.'));
            return;
        }
        // Only reasonably close matches.
        const hits = d.results.filter(r => r.score >= 0.6);
        if (!hits.length) return;
        row.replaceChildren(...hits.map(r => {
            const a = el('a', 'more-like-book'); a.href = `/books/${r.book.id}`; a.title = `${r.book.title}${r.book.authors ? ` by ${r.book.authors}` : ''}`;
            const cover = el('span', 'more-like-cover');
            if (r.book.hasCover) { const img = el('img'); img.loading = 'lazy'; img.alt = ''; img.src = `/api/books/${r.book.id}/cover?size=small`; cover.append(img); }
            else cover.append(el('span', null, r.book.title));
            a.append(cover, el('span', 'more-like-title', r.book.title), el('span', 'more-like-author', r.book.authors ?? ''));
            return a;
        }));
        section.hidden = false;
    }
    moreLikeThis();
})();
