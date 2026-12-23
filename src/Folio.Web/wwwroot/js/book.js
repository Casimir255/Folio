(() => {
    const root = document.querySelector('[data-book]');
    const id = root.dataset.book;
    const mine = root.dataset.mine === 'true';
    const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
    const json = body => ({ method: 'PATCH', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });

    document.getElementById('share-toggle')?.addEventListener('change', async e => {
        const res = await folio.api(`/api/books/${id}`, json({ shared: e.target.checked }));
        if (!res.ok) e.target.checked = !e.target.checked;
    });

    // ---- annotations ----
    root.addEventListener('click', async e => {
        const btn = e.target.closest('[data-delete-annotation]');
        if (!btn || !confirm('Delete this highlight or note?')) return;
        const res = await folio.api(`/api/annotations/${btn.dataset.deleteAnnotation}`, { method: 'DELETE' });
        if (res.ok) btn.closest('.annotation').remove();
    });

    if (!mine) {
        // Tags, rating and details belong to the owner; shelves and notes are handled elsewhere.
        document.getElementById('tags')?.closest('section')?.querySelectorAll('button, input').forEach(el => { el.disabled = true; });
        return;
    }

    // ---- edit details ----
    const view = root.querySelector('.view-mode');
    const form = document.getElementById('edit-form');
    root.querySelector('[data-edit]').addEventListener('click', () => { view.hidden = true; form.hidden = false; form.title.focus(); });
    form.querySelector('[data-cancel]').addEventListener('click', () => { form.hidden = true; view.hidden = false; });
    form.addEventListener('submit', async e => {
        e.preventDefault();
        const f = Object.fromEntries(new FormData(form));
        const body = {
            title: f.title, authors: f.authors, series: f.series, publisher: f.publisher, isbn: f.isbn,
            language: f.language, description: f.description,
            publishedYear: f.publishedYear ? Number(f.publishedYear) : 0,
        };
        if (f.seriesIndex) body.seriesIndex = Number(f.seriesIndex); else body.clearSeriesIndex = true;
        const res = await folio.api(`/api/books/${id}`, json(body));
        if (res.ok) location.reload();
        else alert((await res.json().catch(() => ({}))).error ?? 'Could not save.');
    });

    // ---- rating ----
    const stars = root.querySelector('.stars');
    stars.addEventListener('click', async e => {
        const star = e.target.closest('[data-star]');
        if (!star) return;
        let rating = Number(star.dataset.star);
        if (rating === Number(stars.dataset.rating)) rating = 0; // click the same star again to clear
        const res = await folio.api(`/api/books/${id}`, json({ rating }));
        if (!res.ok) return;
        stars.dataset.rating = rating;
        stars.querySelectorAll('[data-star]').forEach(s => s.classList.toggle('on', Number(s.dataset.star) <= rating));
    });

    // ---- tags ----
    const tagsBox = document.getElementById('tags');
    const tagInput = document.getElementById('tag-input');
    const currentTags = () => [...tagsBox.querySelectorAll('.tag')].map(t => t.dataset.tag);
    async function saveTags(tags) {
        const res = await folio.api(`/api/books/${id}`, json({ tags }));
        if (!res.ok) return;
        const book = await res.json();
        tagsBox.querySelectorAll('.tag').forEach(t => t.remove());
        loadIdeas();
        for (const t of book.tags) {
            const span = document.createElement('span');
            span.className = 'tag';
            span.dataset.tag = t;
            span.innerHTML = `<a href="/library?tag=${encodeURIComponent(t)}">${esc(t)}</a><button aria-label="Remove tag ${esc(t)}">×</button>`;
            tagsBox.insertBefore(span, tagInput);
        }
    }
    tagInput.addEventListener('keydown', e => {
        if (e.key !== 'Enter' && e.key !== ',') return;
        e.preventDefault();
        const value = tagInput.value.trim();
        if (!value) return;
        tagInput.value = '';
        saveTags([...currentTags(), value]);
    });
    tagInput.addEventListener('change', () => {
        // Picking from the suggestion list.
        const value = tagInput.value.trim();
        if (value && [...document.querySelectorAll('#tag-list option')].some(o => o.value === value)) {
            tagInput.value = '';
            saveTags([...currentTags(), value]);
        }
    });
    tagsBox.addEventListener('click', e => {
        const btn = e.target.closest('.tag button');
        if (!btn) return;
        const name = btn.closest('.tag').dataset.tag;
        saveTags(currentTags().filter(t => t !== name));
    });

    // ---- suggested tags (from the local AI search model): click to add, × to say no ----
    const ideas = document.getElementById('tag-ideas');
    async function loadIdeas() {
        const res = await folio.api(`/api/books/${id}/tag-suggestions`).catch(() => null);
        if (!res?.ok) return;
        const { suggestions } = await res.json();
        ideas.querySelectorAll('.tag-idea').forEach(t => t.remove());
        ideas.hidden = !suggestions.length;
        for (const s of suggestions) {
            const chip = document.createElement('span');
            chip.className = 'tag-idea';
            chip.innerHTML = `<button data-add title="${s.yours ? 'Like the other books you gave this tag' : 'Folio thinks this fits'}">+ ${esc(s.name)}</button><button data-no aria-label="Don't suggest ${esc(s.name)} for this book" title="Not for this book">×</button>`;
            chip.querySelector('[data-add]').addEventListener('click', () => saveTags([...currentTags(), s.name]));
            chip.querySelector('[data-no]').addEventListener('click', async () => {
                const no = await folio.api('/api/tags/suggestions', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ name: s.name, dismiss: [id] }) });
                if (no.ok) loadIdeas();
            });
            ideas.append(chip);
        }
    }
    loadIdeas();

    // ---- cover upload ----
    document.getElementById('cover-input').addEventListener('change', async e => {
        const file = e.target.files[0];
        if (!file) return;
        const res = await folio.api(`/api/books/${id}/cover`, { method: 'PUT', headers: { 'Content-Type': file.type }, body: file });
        if (res.ok) location.reload();
        else alert((await res.json().catch(() => ({}))).error ?? 'Could not change the cover.');
    });

    // ---- Open Library lookup ----
    const dialog = document.getElementById('lookup');
    const lookupForm = document.getElementById('lookup-form');
    const results = document.getElementById('lookup-results');
    let candidates = [];
    root.querySelector('[data-lookup]').addEventListener('click', () => { dialog.showModal(); search(); });
    lookupForm.addEventListener('submit', e => { e.preventDefault(); search(); });

    async function search() {
        results.innerHTML = '<p class="text-muted small">Searching…</p>';
        const params = new URLSearchParams(new FormData(lookupForm));
        const res = await folio.api(`/api/metadata/search?${params}`);
        if (!res.ok) { results.innerHTML = `<p class="text-danger small">${esc((await res.json().catch(() => ({}))).detail ?? 'Search failed.')}</p>`; return; }
        candidates = await res.json();
        if (!candidates.length) { results.innerHTML = '<p class="text-muted small">Nothing found. Try a shorter title or just the author\'s last name.</p>'; return; }
        results.innerHTML = candidates.map((c, i) => `
            <button class="lookup-item" data-i="${i}">
                <span class="lookup-cover">${c.coverUrl ? `<img loading="lazy" src="${esc(c.coverUrl)}" alt="">` : ''}</span>
                <span class="text-start">
                    <strong>${esc(c.title)}</strong><br>
                    <span class="small">${esc(c.authors ?? '')}</span><br>
                    <span class="small text-muted">${[c.year, c.publisher, c.pages ? c.pages + ' pages' : null].filter(Boolean).map(esc).join(' · ')}</span>
                </span>
            </button>`).join('');
    }

    results.addEventListener('click', async e => {
        const item = e.target.closest('.lookup-item');
        if (!item) return;
        const c = candidates[Number(item.dataset.i)];
        item.disabled = true;
        item.insertAdjacentHTML('beforeend', '<span class="small text-muted ms-auto">Applying…</span>');
        const res = await folio.api(`/api/books/${id}/metadata`, {
            method: 'POST', headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                key: c.key, title: c.title, authors: c.authors, year: c.year, isbn: c.isbn, publisher: c.publisher,
                coverId: c.coverId, subjects: c.subjects,
                cover: document.getElementById('lookup-cover').checked,
                description: document.getElementById('lookup-desc').checked,
            }),
        });
        if (!res.ok) { alert('Could not apply these details.'); item.disabled = false; return; }
        const body = await res.json();
        if (body.warning) alert(body.warning);
        location.reload();
    });
})();
