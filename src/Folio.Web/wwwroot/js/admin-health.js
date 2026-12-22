// Server admin → Health: what's working, disk space, backups and restoring, recent problems.
(() => {
    const $ = id => document.getElementById(id);
    const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };
    const err = async res => (await res.json().catch(() => ({}))).error ?? `Server answered ${res.status}`;
    const size = b => b >= 1073741824 ? `${(b / 1073741824).toFixed(1)} GB` : b >= 1048576 ? `${(b / 1048576).toFixed(1)} MB` : `${Math.round(b / 1024)} KB`;
    const when = iso => new Date(iso).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' });
    const STATE = { ok: ['Working', 'job-done'], problem: ['Problem', 'job-failed'], waiting: ['Waiting', 'job-queued'], off: ['Off', 'job-canceled'] };

    // The server writes these times in UTC; show them in the admin's own time.
    document.querySelectorAll('time[datetime]').forEach(t => { t.textContent = when(t.dateTime); });

    async function load() {
        const res = await folio.api('/api/admin/health');
        if (!res.ok) { $('health-services').replaceChildren(el('li', 'small text-danger', await err(res))); return; }
        const h = await res.json();
        $('health-services').replaceChildren(...h.services.map(s => {
            const li = el('li');
            const [text, cls] = STATE[s.state] ?? [s.state, ''];
            li.append(el('span', `pill ${cls}`, text), el('strong', null, s.name), el('span', 'setting-help', s.detail));
            return li;
        }));
        $('health-about').textContent = `Running since ${when(h.startedAt)}.`;

        const row = (name, text, cls) => { const tr = el('tr', cls); tr.append(el('td', null, name), el('td', null, text)); return tr; };
        $('health-space').tBodies[0].replaceChildren(...h.space.map(s => row(s.name, size(s.bytes))), row('Folio in all', size(h.space.reduce((n, s) => n + s.bytes, 0)), 'total'));
        $('health-disk').textContent = h.diskTotal ? `${size(h.diskFree)} free of ${size(h.diskTotal)} on this disk.` : '';
        $('health-disk').classList.toggle('text-danger', !!h.diskTotal && h.diskFree < Math.min(h.diskTotal * .05, 5 * 1073741824));

        $('failed-jobs').hidden = !h.failedJobs;
        if (h.failedJobs) {
            const a = el('a', null, `${h.failedJobs} background job${h.failedJobs === 1 ? '' : 's'} failed`); a.href = '/admin/jobs';
            $('failed-jobs').replaceChildren(a);
        }
        $('problems-clear').hidden = !h.problems.length;
        $('problems').replaceChildren(...(h.problems.length ? h.problems.map(p => {
            const li = el('li');
            li.append(el('span', `pill m-0 me-2 ${p.level === 'error' ? 'pill-danger' : ''}`, p.level), el('span', 'text-muted small', `${when(p.at)} · ${p.source}`), el('div', null, p.message));
            if (p.detail) li.append(el('div', 'small text-muted', p.detail));
            return li;
        }) : [el('li', 'text-muted small', 'None.')]));
    }
    load();
    $('problems-clear').addEventListener('click', async () => { await folio.api('/api/admin/health/problems', { method: 'DELETE' }); load(); });

    // ---- backups ----
    const state = $('restore-state');
    const say = (text, kind = 'muted') => { state.textContent = text; state.className = `small mt-2 mb-0 text-${kind}`; };
    $('backup-now').addEventListener('click', async e => {
        e.target.disabled = true;
        e.target.textContent = 'Backing up…';
        const res = await folio.api('/api/admin/backups', { method: 'POST' });
        if (res.ok) { location.reload(); return; }
        say(await err(res), 'danger');
        e.target.disabled = false;
        e.target.textContent = 'Back up database now';
    });

    // ---- restoring ----
    const dialog = $('restore-dialog'), form = $('restore-form');
    let start = null;
    function ask(what, go) { $('restore-what').textContent = what; form.reset(); start = go; dialog.showModal(); }
    document.querySelectorAll('[data-restore]').forEach(b => b.addEventListener('click', () =>
        ask(`The database from ${when(Number(b.dataset.when))}`, () => folio.api(`/api/admin/backups/${b.dataset.restore}/restore`, { method: 'POST' }))));
    $('restore-file').addEventListener('change', e => {
        const file = e.target.files[0];
        e.target.value = '';
        if (file) ask(`${file.name} (${size(file.size)})`, () => folio.api('/api/admin/restore', { method: 'POST', headers: { 'Content-Type': 'application/octet-stream' }, body: file }));
    });
    form.addEventListener('submit', async e => {
        e.preventDefault();
        dialog.close();
        document.querySelectorAll('[data-restore], #backup-now, #restore-file').forEach(b => { b.disabled = true; });
        say('Restoring… Keep this page open.');
        try {
            const res = await start();
            if (!res.ok) say(await err(res), 'danger');
            else {
                const r = await res.json();
                const files = r.files ? ` ${r.files} book and cover files were put back.` : '';
                const missing = r.missingBooks ? ` ${r.missingBooks} book${r.missingBooks === 1 ? ' has' : 's have'} no file here any more; restore a full backup zip to get ${r.missingBooks === 1 ? 'it' : 'them'} back.` : '';
                say(`Restored.${files}${missing} The database from before is in the list as “before a restore”. Reload to see it.`, 'success');
            }
        } catch { say("Couldn't reach the server.", 'danger'); }
        document.querySelectorAll('[data-restore], #backup-now, #restore-file').forEach(b => { b.disabled = false; });
    });
})();
