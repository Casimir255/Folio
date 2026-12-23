// Installable app + offline reading. Saves a book's file, cover, reader page and the scripts it needs
// into the service worker's cache, and remembers the list in localStorage.
window.folioOffline = (() => {
    const BOOKS = 'folio-books-v1', STATIC = 'folio-static-v1', key = 'folio.offline';
    const supported = 'serviceWorker' in navigator && 'caches' in window;
    const list = () => JSON.parse(localStorage.getItem(key) || '{}');
    const store = l => localStorage.setItem(key, JSON.stringify(l));

    if (supported) navigator.serviceWorker.register('/sw.js').catch(e => console.warn('Service worker not registered', e));

    async function save(id) {
        if (!supported) throw new Error('This browser cannot save books for offline reading.');
        const res = await folio.api(`/api/books/${id}`);
        if (!res.ok) throw new Error('Book not found');
        const book = await res.json();
        const books = await caches.open(BOOKS), statics = await caches.open(STATIC);
        const urls = [`/api/books/${id}/file`, `/api/books/${id}/progress`, `/api/books/${id}/annotations`, `/read/${id}`, `/books/${id}`];
        if (book.hasCover) urls.push(`/api/books/${id}/cover`, `/api/books/${id}/cover?size=small`);
        if (book.format === 'Cbz') {
            const count = (await (await folio.api(`/api/books/${id}/pages`)).json()).count;
            urls.push(`/api/books/${id}/pages`);
            for (let n = 1; n <= count; n++) urls.push(`/api/books/${id}/pages/${n}`);
        }
        for (const url of urls) {
            const r = await fetch(url, { credentials: 'same-origin' });
            if (r.ok) await books.put(url, r.clone());
            // The reader page lists the scripts and styles it needs; keep those too.
            if (url === `/read/${id}`) {
                const html = await r.text();
                const assets = [...html.matchAll(/(?:src|href)="(\/(?:lib|js|css)\/[^"]+)"/g)].map(m => m[1]);
                if (book.format === 'Pdf') assets.push('/lib/pdfjs/pdf.min.mjs', '/lib/pdfjs/pdf.worker.min.mjs');
                await Promise.all(assets.map(a => fetch(a).then(x => x.ok && statics.put(a, x)).catch(() => { })));
            }
        }
        const l = list();
        l[id] = { title: book.title, authors: book.authors, format: book.format, savedAt: new Date().toISOString() };
        store(l);
    }

    async function remove(id) {
        const books = await caches.open(BOOKS);
        for (const req of await books.keys()) {
            const path = new URL(req.url).pathname;
            if (path.includes(id)) await books.delete(req);
        }
        const l = list();
        delete l[id];
        store(l);
    }

    async function saveMany(ids) {
        let ok = 0;
        for (const id of ids) { try { await save(id); ok++; } catch (e) { console.warn(e); } }
        alert(`${ok} of ${ids.length} books are now available offline on this device.`);
    }

    // Book page toggle.
    const toggle = document.getElementById('offline-toggle');
    if (toggle) {
        const id = toggle.dataset.book;
        if (!supported) { toggle.disabled = true; toggle.closest('label').title = 'Not supported in this browser'; }
        toggle.checked = !!list()[id];
        toggle.addEventListener('change', async () => {
            const label = document.getElementById('offline-state');
            toggle.disabled = true;
            label.textContent = toggle.checked ? 'Saving…' : 'Removing…';
            try {
                if (toggle.checked) await save(id); else await remove(id);
                label.textContent = toggle.checked ? 'Saved on this device' : '';
            } catch (e) {
                toggle.checked = !toggle.checked;
                label.textContent = e.message;
            }
            toggle.disabled = false;
        });
        if (list()[id]) document.getElementById('offline-state').textContent = 'Saved on this device';
    }

    // Mark saved books in the library grid.
    const saved = list();
    document.querySelectorAll('.book[data-id]').forEach(b => { if (saved[b.dataset.id]) b.classList.add('is-offline'); });
    document.addEventListener('folio:books-added', e => e.detail.forEach(b => { if (list()[b.dataset.id]) b.classList.add('is-offline'); }));

    return { save, remove, saveMany, list, supported };
})();
