(() => {
    const input = document.getElementById('file-input');
    const status = document.getElementById('upload-status');
    const dropzone = document.getElementById('dropzone');
    const accepted = ['.epub', '.pdf', '.cbz', '.mobi', '.azw', '.azw3'];
    const { esc } = folio;
    const size = b => b > 1048576 ? `${(b / 1048576).toFixed(1)} MB` : `${Math.ceil(b / 1024)} KB`;

    // ---- uploads with a progress bar per file ----
    function uploadOne(file, row) {
        return new Promise(resolve => {
            const xhr = new XMLHttpRequest();
            const bar = row.querySelector('.bar span'), state = row.querySelector('.state');
            xhr.open('POST', '/api/books');
            xhr.setRequestHeader('X-CSRF-TOKEN', folio.csrf());
            xhr.upload.onprogress = e => {
                if (!e.lengthComputable) return;
                const pct = Math.round(e.loaded / e.total * 100);
                bar.style.width = `${pct}%`;
                state.textContent = pct < 100 ? `${pct}%` : 'Reading…';
            };
            xhr.onload = () => {
                let result = { status: 'Rejected', error: `Server answered ${xhr.status}` };
                try { if (xhr.status === 200) result = JSON.parse(xhr.responseText)[0]; } catch { }
                bar.style.width = '100%';
                row.classList.add(result.status === 'Added' ? 'done' : 'failed');
                state.textContent = result.status === 'Added' ? 'Added' : result.status === 'Duplicate' ? 'Already here' : 'Failed';
                if (result.error && result.status === 'Rejected') row.insertAdjacentHTML('beforeend', `<span class="why">${esc(result.error)}</span>`);
                resolve({ fileName: file.name, ...result });
            };
            xhr.onerror = () => { row.classList.add('failed'); state.textContent = 'Failed'; resolve({ fileName: file.name, status: 'Rejected', error: 'Network error' }); };
            const form = new FormData();
            form.append('files', file, file.name);
            xhr.send(form);
        });
    }

    async function upload(files) {
        files = [...files].filter(f => accepted.some(ext => f.name.toLowerCase().endsWith(ext)));
        if (!status) return;
        status.hidden = false;
        if (files.length === 0) { status.innerHTML = '<span class="text-danger">Folio reads EPUB, PDF, CBZ and Kindle (MOBI, AZW, AZW3) files.</span>'; return; }
        status.innerHTML = `<strong id="upload-summary">Adding ${files.length} book${files.length > 1 ? 's' : ''}…</strong><ul class="upload-list">${files.map((f, i) =>
            `<li class="upload-row" data-i="${i}"><span class="text-truncate">${esc(f.name)} <span class="text-muted">${size(f.size)}</span></span><span class="bar"><span></span></span><span class="state">Waiting</span></li>`).join('')}</ul>`;
        const rows = status.querySelectorAll('.upload-row');
        const results = [];
        // Two at a time keeps the server busy without flooding it.
        let next = 0;
        async function worker() {
            while (next < files.length) {
                const i = next++;
                results[i] = await uploadOne(files[i], rows[i]);
            }
        }
        await Promise.all([worker(), worker()]);
        const added = results.filter(r => r.status === 'Added').length;
        const problems = results.filter(r => r.status !== 'Added');
        const summary = document.getElementById('upload-summary');
        summary.textContent = `${added} added` + (problems.length ? `, ${problems.length} skipped.` : '.');
        if (added === 0) return;
        // The reasons stay up until they have been read.
        if (problems.some(r => r.status === 'Rejected')) summary.insertAdjacentHTML('beforeend', ` <a href="${esc(location.href)}">Show the new book${added > 1 ? 's' : ''}</a>`);
        else setTimeout(() => location.reload(), problems.length ? 3500 : 900);
    }

    input?.addEventListener('change', () => upload(input.files));

    if (dropzone) {
        let depth = 0;
        const hasFiles = e => [...e.dataTransfer.types].includes('Files');
        window.addEventListener('dragenter', e => { if (!hasFiles(e)) return; depth++; dropzone.hidden = false; });
        window.addEventListener('dragleave', e => { if (!hasFiles(e)) return; if (--depth <= 0) { depth = 0; dropzone.hidden = true; } });
        window.addEventListener('dragover', e => { if (hasFiles(e)) e.preventDefault(); });
        window.addEventListener('drop', e => {
            if (!e.dataTransfer.files.length) return;
            e.preventDefault();
            depth = 0;
            dropzone.hidden = true;
            upload(e.dataTransfer.files);
        });
    }

    document.querySelectorAll('.nav-select').forEach(sel => sel.addEventListener('change', () => { location.href = sel.value; }));

    // ---- a book's "more actions" menu, made from the page's one template the first time it is opened ----
    const menuTemplate = document.getElementById('book-menu-template');
    document.addEventListener('click', e => {
        const btn = e.target.closest('[data-book-menu]');
        if (!btn || !menuTemplate || btn.dataset.bsToggle) return;
        const card = btn.closest('.book'), id = card.dataset.id;
        const menu = menuTemplate.content.firstElementChild.cloneNode(true);
        menu.querySelector('[data-menu="details"]').href = `/books/${id}`;
        menu.querySelector('[data-menu="download"]').href = `/api/books/${id}/file`;
        const onShelves = (card.dataset.shelves || '').toLowerCase().split(' ');
        menu.querySelectorAll('[data-shelf-toggle]').forEach(box => {
            box.dataset.book = id;
            box.checked = onShelves.includes(box.dataset.shelfToggle.toLowerCase());
        });
        const remove = menu.querySelector('[data-menu="delete"]');
        if (card.dataset.mine === '1') { remove.dataset.delete = id; remove.dataset.title = card.dataset.title; if (card.dataset.inFolder) remove.dataset.inFolder = 'true'; }
        else menu.querySelector('[data-menu="mine"]').remove();
        btn.after(menu);
        // From here on it is an ordinary Bootstrap dropdown.
        btn.dataset.bsToggle = 'dropdown';
        bootstrap.Dropdown.getOrCreateInstance(btn).show();
    });

    document.addEventListener('click', async e => {
        const btn = e.target.closest('[data-delete]');
        if (!btn) return;
        const what = btn.dataset.inFolder ? 'Its notes and highlights will be deleted. The file stays in its folder.' : 'The file, its notes and highlights will be deleted.';
        if (!confirm(`Remove "${btn.dataset.title}" from your library? ${what}`)) return;
        const res = await folio.api(`/api/books/${btn.dataset.delete}`, { method: 'DELETE' });
        if (!res.ok) { alert('Could not remove the book.'); return; }
        if (btn.closest('.book')) btn.closest('.book').remove();
        else location.href = '/library';
    });

    // ---- select several books and edit them together ----
    const grid = document.querySelector('.book-grid');
    const bar = document.getElementById('bulk-bar');
    if (!grid || !bar) return;

    // ---- a long library is drawn a few screens at a time ----
    const more = document.getElementById('more-books'), sentinel = document.getElementById('more-books-sentinel');
    function addBooks(howMany) {
        if (!more) return;
        const added = [];
        for (let card = more.content.firstElementChild; card && added.length < howMany; card = more.content.firstElementChild) {
            grid.append(card);
            added.push(card);
        }
        if (!more.content.firstElementChild) sentinel?.remove();
        // Other scripts mark the cards they know about (books saved for offline reading).
        if (added.length) document.dispatchEvent(new CustomEvent('folio:books-added', { detail: added }));
    }
    if (more && sentinel) {
        const near = () => sentinel.isConnected && sentinel.getBoundingClientRect().top < innerHeight + 1500;
        const fill = () => { while (near()) addBooks(120); };
        new IntersectionObserver(fill, { rootMargin: '1500px' }).observe(sentinel);
        addEventListener('scroll', fill, { passive: true });
    }
    const selected = new Set();
    const count = document.getElementById('bulk-count');
    const refresh = () => { count.textContent = `${selected.size} selected`; };

    function setMode(on) {
        grid.classList.toggle('selecting', on);
        bar.hidden = !on;
        if (!on) { selected.clear(); grid.querySelectorAll('.book.selected').forEach(b => b.classList.remove('selected')); }
        refresh();
    }
    document.getElementById('select-mode')?.addEventListener('click', () => setMode(true));
    document.getElementById('select-cancel').addEventListener('click', () => setMode(false));
    document.getElementById('select-all').addEventListener('click', () => {
        addBooks(Infinity); // "All" means every book, not only the ones drawn so far
        grid.querySelectorAll('.book').forEach(b => { selected.add(b.dataset.id); b.classList.add('selected'); });
        refresh();
    });
    grid.addEventListener('click', e => {
        if (!grid.classList.contains('selecting')) return;
        const book = e.target.closest('.book');
        if (!book || e.target.closest('.book-menu')) return;
        e.preventDefault();
        book.classList.toggle('selected');
        book.classList.contains('selected') ? selected.add(book.dataset.id) : selected.delete(book.dataset.id);
        refresh();
    }, true);

    async function run(action, extra = {}) {
        if (!selected.size) return;
        const res = await folio.api('/api/books/bulk', {
            method: 'POST', headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ bookIds: [...selected], action, ...extra }),
        });
        const r = res.ok ? await res.json() : { changed: 0, message: `Server answered ${res.status}` };
        if (r.message) alert(r.message);
        location.reload();
    }

    const tagDialog = document.getElementById('tag-dialog');
    const tagForm = document.getElementById('tag-form');
    let tagAction = 'addTag';
    tagForm.addEventListener('submit', e => { e.preventDefault(); tagDialog.close(); run(tagAction, { tag: tagForm.tag.value }); });

    bar.addEventListener('click', e => {
        const b = e.target.closest('[data-bulk]');
        if (!b || !selected.size) return;
        const action = b.dataset.bulk;
        if (action === 'addTag' || action === 'removeTag') {
            tagAction = action;
            document.getElementById('tag-dialog-title').textContent = action === 'addTag' ? `Add a tag to ${selected.size} books` : `Remove a tag from ${selected.size} books`;
            tagForm.reset();
            tagDialog.showModal();
        } else if (action === 'delete') {
            if (confirm(`Remove ${selected.size} books from your library? Their files and notes will be deleted (files in library folders stay). Books shared by others are skipped.`)) run('delete');
        } else if (action === 'offline') {
            window.folioOffline?.saveMany([...selected]).then(() => setMode(false));
        } else {
            run(action, b.dataset.shelf ? { shelfId: b.dataset.shelf } : {});
        }
    });
})();
