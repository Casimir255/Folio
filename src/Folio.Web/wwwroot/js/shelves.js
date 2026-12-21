(() => {
    const dialog = document.getElementById('shelf-dialog');
    const form = document.getElementById('shelf-form');
    let editing = null; // shelf id being edited, or null for a new shelf

    function openDialog(shelf) {
        editing = shelf?.id ?? null;
        document.getElementById('shelf-dialog-title').textContent = shelf ? 'Edit shelf' : 'New shelf';
        form.name.value = shelf?.name ?? '';
        form.description.value = shelf?.description ?? '';
        const wood = shelf?.wood ?? 'oak';
        form.querySelectorAll('[name=wood]').forEach(r => { r.checked = r.value === wood; });
        const decor = shelf?.decor ?? 'auto';
        form.querySelectorAll('[name=decor]').forEach(r => { r.checked = r.value === decor; });
        dialog.showModal();
        form.name.focus();
    }

    document.querySelectorAll('[data-new-shelf]').forEach(b => b.addEventListener('click', () => openDialog(null)));
    dialog?.querySelectorAll('[data-close]').forEach(b => b.addEventListener('click', () => dialog.close()));

    form?.addEventListener('submit', async e => {
        e.preventDefault();
        const body = {
            name: form.name.value,
            description: form.description.value,
            wood: form.querySelector('[name=wood]:checked')?.value,
            decor: form.querySelector('[name=decor]:checked')?.value,
        };
        const res = await folio.api(editing ? `/api/shelves/${editing}` : '/api/shelves', {
            method: editing ? 'PATCH' : 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(body),
        });
        if (!res.ok) { alert((await res.json().catch(() => ({}))).error ?? 'Could not save the shelf.'); return; }
        dialog.close();
        location.reload();
    });

    // ---- single shelf page ----
    const header = document.querySelector('[data-shelf]');
    if (header) {
        const id = header.dataset.shelf;
        document.querySelector('[data-edit-shelf]')?.addEventListener('click', () =>
            openDialog({ id, name: header.dataset.name, description: header.dataset.description, wood: header.dataset.wood, decor: header.dataset.decor }));

        document.querySelector('[data-delete-shelf]')?.addEventListener('click', async () => {
            if (!confirm(`Delete the shelf "${header.dataset.name}"? The books stay in your library.`)) return;
            const res = await folio.api(`/api/shelves/${id}`, { method: 'DELETE' });
            if (res.ok) location.href = '/shelves';
        });

        document.getElementById('shelf-sort')?.addEventListener('change', async e => {
            await folio.api(`/api/shelves/${id}`, {
                method: 'PATCH', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ sort: e.target.value }),
            });
            location.reload();
        });

        const picker = document.getElementById('picker');
        document.querySelector('[data-add-books]')?.addEventListener('click', () => picker.showModal());
        picker?.querySelector('[data-close]')?.addEventListener('click', () => picker.close());
        document.getElementById('picker-filter')?.addEventListener('input', e => {
            const q = e.target.value.trim().toLowerCase();
            picker.querySelectorAll('.picker-item').forEach(el => { el.hidden = q && !el.dataset.search.includes(q); });
        });
        document.getElementById('picker-add')?.addEventListener('click', async () => {
            const ids = [...picker.querySelectorAll('input[type=checkbox]:checked')].map(c => c.value);
            for (const bookId of ids) await folio.api(`/api/shelves/${id}/books/${bookId}`, { method: 'PUT' });
            location.reload();
        });
    }

    // ---- reorder shelves on the overview by dragging the handle ----
    const list = document.getElementById('shelf-list');
    if (list) {
        let dragging = null;
        list.addEventListener('dragstart', e => {
            const handle = e.target.closest?.('.drag-handle');
            if (!handle) return;
            dragging = handle.closest('.shelf-section');
            e.dataTransfer.effectAllowed = 'move';
            e.dataTransfer.setData('text/plain', 'shelf');
            e.dataTransfer.setDragImage(dragging, 20, 20);
            e.stopPropagation();
        }, true);
        list.addEventListener('dragover', e => {
            if (!dragging) return;
            const over = e.target.closest('.shelf-section');
            if (!over || over === dragging) return;
            e.preventDefault();
            e.stopPropagation();
            const r = over.getBoundingClientRect();
            list.insertBefore(dragging, e.clientY > r.top + r.height / 2 ? over.nextSibling : over);
        }, true);
        list.addEventListener('dragend', async () => {
            if (!dragging) return;
            dragging = null;
            const ids = [...list.querySelectorAll('[data-shelf-section]')].map(s => s.dataset.shelfSection);
            await folio.api('/api/shelves/order', { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(ids) });
        });
    }
})();
