// Server admin → Library folders: the list with scan progress, adding, moving and taking folders off.
(() => {
    const $ = id => document.getElementById(id);
    const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };
    const json = (method, body) => ({ method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
    const err = async res => (await res.json().catch(() => ({}))).error ?? `Server answered ${res.status}`;
    const when = iso => new Date(iso).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' });
    const count = (n, one, many = one + 's') => `${n.toLocaleString()} ${n === 1 ? one : many}`;
    const say = (text, bad = false) => { $('folder-state').textContent = text; $('folder-state').classList.toggle('text-danger', bad); };
    const list = $('folders');
    const KINDS = { missing: 'File is gone', removed: 'Removed in Folio', duplicate: 'Already in the library', rejected: "Can't be read", problem: 'Problem' };
    const open = new Set();   // folders whose file list is showing
    let folders = [], timer = 0;

    function button(text, act, cls = 'btn-light') {
        const b = el('button', `btn btn-sm ${cls}`, text);
        b.type = 'button'; b.dataset.act = act;
        return b;
    }

    function card(f) {
        const box = el('article', 'folder');
        box.dataset.id = f.id;
        const head = el('div', 'folder-head');
        head.append(el('strong', 'folder-name', f.path), el('span', 'small text-muted', f.owner ?? ''));
        box.append(head);
        const facts = [count(f.books, 'book')];
        if (f.missing) facts.push(`${count(f.missing, 'file')} gone`);
        if (f.skipped) facts.push(`${f.skipped.toLocaleString()} left out`);
        facts.push(f.scannedAt ? `looked through ${when(f.scannedAt)}` : 'not looked through yet');
        box.append(el('div', 'small text-muted', facts.join(' · ')));
        if (f.problem) box.append(el('p', 'small text-danger mt-1 mb-0', f.problem));
        if (f.scan) {
            const bar = el('div', 'job-bar mt-2'), fill = el('div');
            fill.style.width = `${Math.round(f.scan.progress * 100)}%`;
            bar.append(fill);
            box.append(bar, el('div', 'small text-muted folder-doing', f.scan.message ?? 'Working…'));
        }
        const share = el('label', 'form-check form-switch small mt-2 mb-0'), tick = el('input', 'form-check-input');
        tick.type = 'checkbox'; tick.checked = f.shared; tick.dataset.act = 'share';
        share.append(tick, ' ', el('span', 'form-check-label', 'Everyone on this server can read these books'));
        const acts = el('div', 'd-flex flex-wrap gap-2 mt-2');
        const scan = button('Look now', 'scan');
        scan.disabled = !!f.scan;
        acts.append(scan);
        if (f.missing || f.skipped) acts.append(button(open.has(f.id) ? 'Hide files' : 'Show files left out or gone', 'files'));
        acts.append(button('Change path', 'move'), button('Take off Folio', 'remove', 'btn-light text-danger'));
        box.append(share, acts);
        if (open.has(f.id)) box.append(el('div', 'folder-files'));
        return box;
    }

    async function load() {
        clearTimeout(timer);
        const res = await folio.api('/api/admin/folders');
        if (!res.ok) { list.replaceChildren(el('p', 'small text-danger mb-0', await err(res))); return; }
        folders = await res.json();
        const focus = document.activeElement?.closest?.('.folder') ? [document.activeElement.closest('.folder').dataset.id, document.activeElement.dataset.act] : null;
        // Keep the file lists on screen while the rest is drawn again.
        const files = new Map([...list.querySelectorAll('.folder')].map(b => [Number(b.dataset.id), b.querySelector('.folder-files')]));
        list.replaceChildren(...(folders.length ? folders.map(card) : [el('p', 'small text-muted mb-0', 'No folders yet.')]));
        for (const box of list.querySelectorAll('.folder')) {
            const old = files.get(Number(box.dataset.id));
            if (old && box.querySelector('.folder-files')) box.querySelector('.folder-files').replaceWith(old);
        }
        if (focus) list.querySelector(`.folder[data-id="${focus[0]}"] [data-act="${focus[1]}"]`)?.focus();
        timer = setTimeout(load, folders.some(f => f.scan) ? 2000 : 15000);
    }

    async function showFiles(id) {
        const out = list.querySelector(`.folder[data-id="${id}"] .folder-files`);
        const res = await folio.api(`/api/admin/folders/${id}/files`);
        if (!out) return;
        if (!res.ok) { out.replaceChildren(el('p', 'small text-danger', await err(res))); return; }
        const files = await res.json();
        const ul = el('ul', 'problem-list mt-2');
        for (const f of files) {
            const li = el('li');
            li.append(el('span', `pill m-0 me-2 ${f.state === 'missing' || f.state === 'rejected' || f.state === 'problem' ? 'pill-danger' : ''}`, KINDS[f.state] ?? f.state), document.createTextNode(f.path));
            if (f.note) li.append(el('div', 'small text-muted', f.note));
            ul.append(li);
        }
        if (!files.length) ul.append(el('li', 'text-muted small', 'None.'));
        if (files.length === 500) ul.append(el('li', 'text-muted small', 'Only the first 500 are shown.'));
        const acts = el('div', 'd-flex flex-wrap gap-2');
        if (files.some(f => f.state !== 'missing')) acts.append(button('Try the left-out files again', 'again'));
        if (files.some(f => f.state === 'missing')) acts.append(button('Remove books whose files are gone', 'missing', 'btn-light text-danger'));
        out.replaceChildren(ul, acts);
    }

    list.addEventListener('click', async e => {
        const act = e.target.closest('[data-act]')?.dataset.act, f = folders.find(x => x.id === Number(e.target.closest('.folder')?.dataset.id));
        if (!act || !f || act === 'share') return;
        const url = `/api/admin/folders/${f.id}`;
        let res;
        if (act === 'files') {
            if (open.delete(f.id)) { await load(); return; }
            open.add(f.id);
            await load();
            showFiles(f.id);
            return;
        }
        if (act === 'move') {
            const form = $('folder-move-form');
            form.dataset.id = f.id; form.path.value = f.path; $('folder-move-state').textContent = '';
            $('folder-move').showModal();
            return;
        }
        if (act === 'remove') {
            const dialog = $('folder-remove');
            $('folder-remove-what').textContent = `${f.path} (${count(f.books, 'book')})`;
            dialog.returnValue = '';
            dialog.dataset.id = f.id;
            dialog.showModal();
            return;
        }
        if (act === 'scan') res = await folio.api(`${url}/scan`, { method: 'POST' });
        if (act === 'again') res = await folio.api(`${url}/scan?again=true`, { method: 'POST' });
        if (act === 'missing') {
            if (!confirm(`Remove ${count(f.missing, 'book')} whose ${f.missing === 1 ? 'file is' : 'files are'} gone? Everyone's place and notes in them are deleted.`)) return;
            res = await folio.api(`${url}/missing`, { method: 'DELETE' });
        }
        if (!res.ok) { say(await err(res), true); return; }
        if (act !== 'scan') open.delete(f.id);
        say('');
        load();
    });

    list.addEventListener('change', async e => {
        if (e.target.dataset.act !== 'share') return;
        const res = await folio.api(`/api/admin/folders/${e.target.closest('.folder').dataset.id}`, json('PATCH', { shared: e.target.checked }));
        if (!res.ok) say(await err(res), true);
        load();
    });

    $('folder-remove').addEventListener('close', async e => {
        if (e.target.returnValue !== 'yes') return;
        say('Taking the folder off…');
        const res = await folio.api(`/api/admin/folders/${e.target.dataset.id}`, { method: 'DELETE' });
        say(res.ok ? 'The folder is off Folio. Its files are untouched.' : await err(res), !res.ok);
        load();
    });

    $('folder-move').querySelector('[data-close]').addEventListener('click', () => $('folder-move').close());
    $('folder-move-form').addEventListener('submit', async e => {
        e.preventDefault();
        const res = await folio.api(`/api/admin/folders/${e.target.dataset.id}`, json('PATCH', { path: e.target.path.value }));
        if (!res.ok) { $('folder-move-state').textContent = await err(res); return; }
        $('folder-move').close();
        load();
    });

    $('folder-form').addEventListener('submit', async e => {
        e.preventDefault();
        const form = e.target;
        const res = await folio.api('/api/admin/folders', json('POST', { path: form.path.value, ownerId: form.ownerId.value, shared: form.shared.checked }));
        if (!res.ok) { say(await err(res), true); return; }
        form.path.value = '';
        say('Added. Its books appear as Folio reads them.');
        load();
    });

    load();
})();
