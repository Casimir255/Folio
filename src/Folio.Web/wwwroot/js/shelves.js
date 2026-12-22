(() => {
    const dialog = document.getElementById('shelf-dialog');
    const form = document.getElementById('shelf-form');
    let editing = null; // shelf id being edited, or null for a new shelf
    let smart = false;  // whether the shelf in the dialog fills itself from rules
    const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };
    const asJson = (method, body) => ({ method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });

    function openDialog(shelf, asSmart = false) {
        editing = shelf?.id ?? null;
        smart = asSmart;
        document.getElementById('shelf-dialog-title').textContent = `${shelf ? 'Edit' : 'New'} ${smart ? 'smart shelf' : 'shelf'}`;
        dialog.classList.toggle('wide', smart);
        document.getElementById('shelf-smart-hint').hidden = !smart;
        rulesBox.hidden = !smart;
        if (smart) openRules(shelf?.rules);
        form.name.value = shelf?.name ?? '';
        form.description.value = shelf?.description ?? '';
        const wood = shelf?.wood ?? 'oak';
        form.querySelectorAll('[name=wood]').forEach(r => { r.checked = r.value === wood; });
        const decor = shelf?.decor ?? 'auto';
        form.querySelectorAll('[name=decor]').forEach(r => { r.checked = r.value === decor; });
        dialog.showModal();
        form.name.focus();
    }

    // ---- rules of a smart shelf ----
    const rulesBox = document.getElementById('shelf-rules');
    const rows = document.getElementById('rule-rows');
    const preview = document.getElementById('rule-preview');
    const is = [['Is', 'is'], ['IsNot', 'is not']], range = [['AtLeast', 'at least'], ['AtMost', 'at most']];
    const FIELDS = {
        Tag: { label: 'Tag', ops: is, list: 'rule-tags' },
        About: { label: 'Subject', ops: [['Is', 'is about'], ['Loosely', 'is loosely about'], ['Closely', 'is closely about']], hint: 'e.g. life at sea' },
        Author: { label: 'Author', ops: [['Contains', 'is'], ['IsNot', 'is not']], list: 'rule-authors' },
        Series: { label: 'Series', ops: is, list: 'rule-series' },
        Title: { label: 'Title', ops: [['Contains', 'contains']] },
        Status: { label: 'Reading status', ops: is, choices: [['Unread', 'Unread'], ['Reading', 'Reading'], ['Finished', 'Finished']] },
        Rating: { label: 'Rating', ops: [...range, ['Is', 'is']], choices: [['5', '★★★★★'], ['4', '★★★★'], ['3', '★★★'], ['2', '★★'], ['1', '★'], ['0', 'Not rated']] },
        Added: { label: 'Added', ops: [['Within', 'in the last'], ['Before', 'more than']], number: 30, after: { Within: 'days', Before: 'days ago' } },
        Year: { label: 'Published', ops: [['AtLeast', 'in or after'], ['AtMost', 'in or before']], number: 2000 },
        Pages: { label: 'Length', ops: range, number: 300, after: 'pages' },
        Format: { label: 'Format', ops: is, choices: [['Epub', 'EPUB'], ['Pdf', 'PDF'], ['Cbz', 'Comic (CBZ)']] },
        Owner: { label: 'Owner', ops: [['Is', 'is']], choices: [['mine', 'Me'], ['shared', 'Someone who shared it']] },
    };
    const STARTERS = [
        ['Recently added', [['Added', 'Within', '30']]],
        ['Top rated', [['Rating', 'AtLeast', '4']]],
        ['Short and unread', [['Status', 'Is', 'Unread'], ['Pages', 'AtMost', '250']]],
        ['Half-read', [['Status', 'Is', 'Reading']]],
        ['About a subject', [['About', 'Is', '']]],
    ];

    function select(options, value, label) {
        const s = el('select', 'form-select form-select-sm');
        s.setAttribute('aria-label', label);
        for (const [v, text] of options) s.append(new Option(text, v, false, v === value));
        return s;
    }

    function addRule(field = 'Tag', op, value) {
        const row = el('div', 'rule-row');
        const fieldBox = select(Object.entries(FIELDS).map(([k, f]) => [k, f.label]), field, 'What to look at');
        const rest = el('span', 'rule-rest');
        const remove = el('button', 'btn btn-light btn-sm', '×');
        remove.type = 'button';
        remove.setAttribute('aria-label', 'Remove this rule');
        function draw(op, value) {
            const f = FIELDS[fieldBox.value];
            const opBox = select(f.ops, op ?? f.ops[0][0], 'How to compare');
            opBox.classList.add('rule-op');
            let input;
            if (f.choices) input = select(f.choices, value ?? f.choices[0][0], f.label);
            else {
                input = el('input', 'form-control form-control-sm');
                input.type = f.number ? 'number' : 'text';
                input.maxLength = 200;
                input.placeholder = f.hint ?? '';
                input.setAttribute('aria-label', f.label);
                if (f.list) input.setAttribute('list', f.list);
                input.value = value ?? f.number ?? '';
            }
            input.classList.add('rule-value');
            const after = el('span', 'small text-muted');
            const setAfter = () => { after.textContent = typeof f.after === 'object' ? f.after[opBox.value] : f.after ?? ''; };
            opBox.addEventListener('change', setAfter);
            setAfter();
            rest.replaceChildren(opBox, input, after);
        }
        fieldBox.addEventListener('change', () => { draw(); rest.querySelector('.rule-value').focus(); });
        remove.addEventListener('click', () => { row.remove(); showPreview(); });
        draw(op, value);
        fieldBox.classList.add('rule-field');
        row.append(fieldBox, rest, remove);
        rows.append(row);
        return row;
    }

    const readRules = () => ({
        any: form.any.value === 'true',
        rules: [...rows.children].map(r => ({
            field: r.querySelector('.rule-field').value, op: r.querySelector('.rule-op').value, value: r.querySelector('.rule-value').value.trim(),
        })),
    });

    async function openRules(rules) {
        form.any.value = String(rules?.any ?? false);
        rows.replaceChildren();
        for (const r of rules?.rules ?? []) addRule(r.field, r.op, r.value);
        if (!rows.children.length) addRule();
        const starters = document.getElementById('rule-starters');
        starters.hidden = !!rules;
        starters.replaceChildren(...STARTERS.map(([name, list]) => {
            const b = el('button', 'btn btn-light btn-sm', name);
            b.type = 'button';
            b.addEventListener('click', () => {
                rows.replaceChildren();
                list.forEach(r => addRule(...r));
                if (list.some(r => r[2] === '')) rows.querySelector('.rule-value').focus();
                else if (!form.name.value) form.name.value = name;
                showPreview();
            });
            return b;
        }));
        showPreview();
        const res = await folio.api('/api/shelves/choices');
        if (!res.ok) return;
        const choices = await res.json();
        for (const key of ['tags', 'authors', 'series'])
            document.getElementById(`rule-${key}`).replaceChildren(...choices[key].map(v => new Option(v, v)));
    }

    // The books the rules find right now, as a small shelf.
    let asked = 0, timer;
    function showPreview() {
        clearTimeout(timer);
        const mine = ++asked;
        timer = setTimeout(async () => {
            const rules = readRules();
            rules.rules = rules.rules.filter(r => r.value !== '');
            if (!rules.rules.length) { preview.replaceChildren(); return; }
            const res = await folio.api('/api/shelves/preview', asJson('POST', rules));
            const p = await res.json().catch(() => ({}));
            if (mine !== asked) return; // the rules changed while this was on its way
            if (!res.ok) { preview.replaceChildren(el('p', 'small text-danger m-0', p.error ?? 'Could not check these rules.')); return; }
            const line = el('p', 'small text-muted m-0', p.count === 0 ? 'No books fit right now.' : `${p.count} ${p.count === 1 ? 'book fits' : 'books fit'} right now`);
            const shelf = el('div', `mini-shelf wood-${form.querySelector('[name=wood]:checked')?.value ?? 'oak'}`);
            shelf.append(...p.books.map(b => {
                const s = el('span', 'mini-spine', b.title);
                s.title = b.authors ? `${b.title} · ${b.authors}` : b.title;
                s.style.cssText = `--c:${b.color};--w:${Math.round(b.width * .6)}px;--h:${b.height}%`;
                return s;
            }));
            preview.replaceChildren(line, ...(p.count ? [shelf] : []), ...(p.note ? [el('p', 'small text-muted m-0', p.note)] : []));
        }, 300);
    }
    rulesBox?.addEventListener('input', showPreview);
    rulesBox?.addEventListener('change', showPreview);
    document.getElementById('rule-add')?.addEventListener('click', () => addRule().querySelector('.rule-field').focus());
    form?.querySelectorAll('[name=wood]').forEach(r => r.addEventListener('change', () => {
        const shelf = preview.querySelector('.mini-shelf');
        if (shelf) shelf.className = `mini-shelf wood-${r.value}`;
    }));

    document.querySelectorAll('[data-new-shelf]').forEach(b => b.addEventListener('click', () => openDialog(null, b.dataset.newShelf === 'smart')));
    dialog?.querySelectorAll('[data-close]').forEach(b => b.addEventListener('click', () => dialog.close()));

    form?.addEventListener('submit', async e => {
        e.preventDefault();
        const body = {
            name: form.name.value,
            description: form.description.value,
            wood: form.querySelector('[name=wood]:checked')?.value,
            decor: form.querySelector('[name=decor]:checked')?.value,
        };
        if (smart) body.rules = readRules();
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
            openDialog({ id, name: header.dataset.name, description: header.dataset.description, wood: header.dataset.wood, decor: header.dataset.decor,
                rules: header.dataset.rules ? JSON.parse(header.dataset.rules) : null }, !!header.dataset.rules));

        document.querySelectorAll('[data-put-back]').forEach(b => b.addEventListener('click', async () => {
            const res = await folio.api(`/api/shelves/${id}/books/${b.dataset.putBack}`, { method: 'PUT' });
            if (res.ok) location.reload();
        }));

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
