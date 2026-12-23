// Bookcase behaviour: spine colours from covers, a details card on click, and drag and drop
// (reorder within a shelf, or drop onto another shelf to add the book there).
(() => {
    const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

    // ---- spine colours from cover images ----
    const colorKey = 'folio.spineColors.v1';
    const colors = JSON.parse(localStorage.getItem(colorKey) || '{}');
    const saveColors = () => { try { localStorage.setItem(colorKey, JSON.stringify(colors)); } catch { } };

    function applyColor(spine, c) {
        spine.style.setProperty('--c', c.color);
        spine.classList.toggle('light', c.light);
    }

    function sampleCover(spine) {
        const id = spine.dataset.id;
        if (colors[id]) { applyColor(spine, colors[id]); return; }
        const img = new Image();
        img.onload = () => {
            const canvas = document.createElement('canvas');
            canvas.width = 24; canvas.height = 36;
            const ctx = canvas.getContext('2d', { willReadFrequently: true });
            ctx.drawImage(img, 0, 0, 24, 36);
            const data = ctx.getImageData(0, 0, 24, 36).data;
            // Average of the more saturated pixels, so a white border doesn't wash it out.
            let r = 0, g = 0, b = 0, n = 0, ar = 0, ag = 0, ab = 0;
            for (let i = 0; i < data.length; i += 4) {
                const R = data[i], G = data[i + 1], B = data[i + 2];
                ar += R; ag += G; ab += B;
                const max = Math.max(R, G, B), min = Math.min(R, G, B);
                if (max - min > 30 && max > 40 && min < 225) { r += R; g += G; b += B; n++; }
            }
            const total = data.length / 4;
            if (n < total * 0.08) { r = ar; g = ag; b = ab; n = total; }
            r = Math.round(r / n); g = Math.round(g / n); b = Math.round(b / n);
            const lum = 0.2126 * r + 0.7152 * g + 0.0722 * b;
            const c = { color: `rgb(${r},${g},${b})`, light: lum > 160 };
            colors[id] = c;
            saveColors();
            document.querySelectorAll(`.spine[data-id="${id}"]`).forEach(sp => applyColor(sp, c));
        };
        img.src = `/api/books/${id}/cover?size=small`;
    }

    const observer = 'IntersectionObserver' in window ? new IntersectionObserver(entries => {
        for (const e of entries) {
            if (!e.isIntersecting) continue;
            observer.unobserve(e.target);
            sampleCover(e.target);
        }
    }, { rootMargin: '200px' }) : null;

    document.querySelectorAll('.bookcase:not(.show-covers) .spine[data-has-cover="1"]').forEach(s => {
        if (colors[s.dataset.id]) applyColor(s, colors[s.dataset.id]);
        else if (observer) observer.observe(s);
    });

    // ---- details card ----
    let card;
    function closeCard() {
        card?.remove();
        card = null;
        document.querySelectorAll('.spine.pulled').forEach(s => s.classList.remove('pulled'));
    }

    function openCard(spine) {
        closeCard();
        spine.classList.add('pulled');
        const d = spine.dataset;
        const shelfId = spine.closest('.bookcase')?.dataset.shelfId;
        const pct = Math.round(Number(d.percent) * 100);
        card = document.createElement('div');
        card.className = 'book-card';
        card.innerHTML = `
            <div class="book-card-cover">${d.hasCover === '1' ? `<img src="/api/books/${d.id}/cover?size=small" alt="">` : `<div class="cover-placeholder small">${esc(d.title)}</div>`}</div>
            <div class="book-card-body">
                <div class="book-card-title">${esc(d.title)}</div>
                <div class="text-muted small">${esc(d.authors || 'Unknown author')}</div>
                ${d.series ? `<div class="small book-series">${esc(d.series)}</div>` : ''}
                ${pct > 0 ? `<div class="progress-line mt-2"><span style="width:${pct}%"></span></div><div class="small text-muted">${pct}% read</div>` : ''}
                <div class="d-flex flex-wrap gap-1 mt-2">
                    <a class="btn btn-primary btn-sm" href="/read/${d.id}">${pct > 0 && pct < 99 ? 'Continue' : 'Read'}</a>
                    <a class="btn btn-light btn-sm" href="/books/${d.id}">Details</a>
                    ${shelfId ? `<button class="btn btn-light btn-sm text-danger" data-unshelve>Remove from shelf</button>` : ''}
                </div>
            </div>`;
        document.body.appendChild(card);
        const r = spine.getBoundingClientRect();
        const w = card.offsetWidth, h = card.offsetHeight;
        let left = r.left + r.width / 2 - w / 2 + scrollX;
        left = Math.max(scrollX + 8, Math.min(left, scrollX + document.documentElement.clientWidth - w - 8));
        let top = r.top + scrollY - h - 10;
        if (top < scrollY + 8) top = r.bottom + scrollY + 10;
        card.style.left = `${left}px`;
        card.style.top = `${top}px`;
        card.querySelector('[data-unshelve]')?.addEventListener('click', async () => {
            const res = await folio.api(`/api/shelves/${shelfId}/books/${d.id}`, { method: 'DELETE' });
            if (res.ok) { spine.closest('.slot').remove(); closeCard(); }
        });
    }

    document.addEventListener('click', e => {
        const spine = e.target.closest('.bookcase .spine');
        if (spine) {
            e.preventDefault();
            if (spine.classList.contains('pulled')) closeCard();
            else openCard(spine);
            return;
        }
        if (card && !card.contains(e.target)) closeCard();
    });
    document.addEventListener('keydown', e => { if (e.key === 'Escape') closeCard(); });
    window.addEventListener('resize', closeCard);

    // ---- drag and drop ----
    let dragged = null;      // the .slot being dragged
    let origin = null;       // its bookcase
    let placeholderMoved = false;

    document.addEventListener('dragstart', e => {
        const slot = e.target.closest?.('.bookcase .slot');
        if (!slot) return;
        closeCard();
        dragged = slot;
        origin = slot.closest('.bookcase');
        placeholderMoved = false;
        e.dataTransfer.effectAllowed = 'copyMove';
        e.dataTransfer.setData('text/plain', slot.dataset.id);
        setTimeout(() => slot.classList.add('dragging'), 0);
    });

    document.addEventListener('dragover', e => {
        if (!dragged) return;
        const bookcase = e.target.closest('.bookcase');
        document.querySelectorAll('.bookcase.drop-target').forEach(b => { if (b !== bookcase) b.classList.remove('drop-target'); });
        if (!bookcase) return;
        const sameShelf = bookcase === origin;
        if (sameShelf && origin.dataset.reorderable !== 'true') return;
        if (!sameShelf && !bookcase.dataset.shelfId) return; // automatic shelves can't receive books
        e.preventDefault();
        e.dataTransfer.dropEffect = sameShelf ? 'move' : 'copy';
        if (!sameShelf) { bookcase.classList.add('drop-target'); return; }

        const over = e.target.closest('.slot');
        if (!over || over === dragged) return;
        const r = over.getBoundingClientRect();
        const after = e.clientX > r.left + r.width / 2;
        over.parentNode.insertBefore(dragged, after ? over.nextSibling : over);
        placeholderMoved = true;
    });

    document.addEventListener('drop', async e => {
        if (!dragged) return;
        const bookcase = e.target.closest('.bookcase');
        e.preventDefault();
        const slot = dragged, from = origin;
        if (bookcase && bookcase !== from && bookcase.dataset.shelfId) {
            bookcase.classList.remove('drop-target');
            const res = await folio.api(`/api/shelves/${bookcase.dataset.shelfId}/books/${slot.dataset.id}`, { method: 'PUT' });
            if (res.ok && !bookcase.querySelector(`.slot[data-id="${slot.dataset.id}"]`)) {
                const copy = slot.cloneNode(true);
                copy.classList.remove('dragging');
                bookcase.querySelector('.bookcase-empty')?.remove();
                bookcase.querySelector('.bookcase-inner').appendChild(copy);
                copy.classList.add('just-added');
                const count = bookcase.closest('.shelf-section')?.querySelector('.count');
                if (count) { const n = bookcase.querySelectorAll('.slot').length; count.textContent = `${n} ${n === 1 ? 'book' : 'books'}`; }
            }
        }
    });

    document.addEventListener('dragend', async () => {
        if (!dragged) return;
        const slot = dragged, from = origin;
        slot.classList.remove('dragging');
        document.querySelectorAll('.bookcase.drop-target').forEach(b => b.classList.remove('drop-target'));
        dragged = origin = null;
        if (placeholderMoved && from.dataset.shelfId && from.dataset.reorderable === 'true') {
            const ids = [...from.querySelectorAll('.slot')].map(s => s.dataset.id);
            await folio.api(`/api/shelves/${from.dataset.shelfId}/books`, {
                method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(ids),
            });
        }
    });
})();
