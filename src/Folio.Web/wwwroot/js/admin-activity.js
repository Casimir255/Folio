// Server admin → Activity: sign-ins and admin changes, newest first.
(() => {
    const body = document.getElementById('activity-body'), kind = document.getElementById('activity-kind'), more = document.getElementById('activity-more');
    const PAGE = 100;
    let last = null, run = 0;

    async function load(fresh) {
        const token = ++run;
        const query = new URLSearchParams({ take: PAGE });
        if (kind.value) query.set('kind', kind.value);
        if (!fresh && last) query.set('before', last);
        const res = await folio.api(`/api/admin/activity?${query}`);
        if (token !== run) return;
        const rows = res.ok ? await res.json() : [];
        if (fresh) body.replaceChildren();
        for (const a of rows) {
            const tr = document.createElement('tr');
            const cells = [new Date(a.at).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' }), a.who ?? '—', a.what, a.ip ?? ''];
            for (const text of cells) { const td = document.createElement('td'); td.textContent = text; tr.append(td); }
            if (a.kind === 'SignInFailed') tr.className = 'failed';
            body.append(tr);
        }
        if (!body.children.length) {
            const td = document.createElement('td');
            td.colSpan = 4; td.className = 'text-muted'; td.textContent = res.ok ? 'Nothing yet.' : "Couldn't load the activity.";
            body.append(document.createElement('tr')); body.firstChild.append(td);
        }
        last = rows.at(-1)?.id ?? last;
        more.hidden = rows.length < PAGE;
    }
    kind.addEventListener('change', () => { last = null; load(true); });
    more.addEventListener('click', () => load(false));
    load(true);
})();
