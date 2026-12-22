(() => {
    const json = (method, body) => ({ method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
    const err = async res => (await res.json().catch(() => ({}))).error ?? `Server answered ${res.status}`;

    document.querySelectorAll('[data-open]').forEach(b => b.addEventListener('click', () => document.getElementById(b.dataset.open).showModal()));

    const form = document.getElementById('new-user-form');
    document.getElementById('gen-password').addEventListener('click', () => {
        const chars = 'abcdefghjkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789';
        const pick = () => chars[crypto.getRandomValues(new Uint32Array(1))[0] % chars.length];
        form.password.value = Array.from({ length: 12 }, pick).join('') + 'A7';
    });
    form.addEventListener('submit', async e => {
        e.preventDefault();
        const res = await folio.api('/api/admin/users', json('POST', { email: form.email.value, password: form.password.value, isAdmin: form.isAdmin.checked }));
        if (res.ok) { location.reload(); return; }
        const p = document.getElementById('new-user-error');
        p.textContent = await err(res);
        p.hidden = false;
    });

    document.getElementById('allow-registration').addEventListener('change', async e => {
        const res = await folio.api('/api/admin/settings', json('PUT', { allowRegistration: e.target.checked }));
        if (!res.ok) e.target.checked = !e.target.checked;
    });

    document.addEventListener('click', async e => {
        const btn = e.target.closest('[data-action]');
        if (!btn) return;
        const row = btn.closest('[data-user]');
        const id = row.dataset.user, email = row.dataset.email;
        let res;
        switch (btn.dataset.action) {
            case 'reset': {
                if (!confirm(`Give ${email} a new temporary password? Their current password will stop working.`)) return;
                res = await folio.api(`/api/admin/users/${id}/reset-password`, { method: 'POST' });
                if (!res.ok) break;
                const { temporaryPassword } = await res.json();
                document.getElementById('temp-for').textContent = email;
                document.getElementById('temp-value').textContent = temporaryPassword;
                document.getElementById('temp-password').showModal();
                return;
            }
            case 'storage':
                openStorage(id, email, row.dataset.limit);
                return;
            case 'admin':
                res = await folio.api(`/api/admin/users/${id}/admin`, json('PUT', { isAdmin: btn.dataset.value === 'true' }));
                break;
            case 'lock':
                res = await folio.api(`/api/admin/users/${id}/lock`, json('PUT', { locked: btn.dataset.value === 'true' }));
                break;
            case 'delete':
                if (prompt(`This deletes ${email}, their books, shelves and notes. Type DELETE to confirm.`) !== 'DELETE') return;
                res = await folio.api(`/api/admin/users/${id}`, { method: 'DELETE' });
                break;
        }
        if (res.ok) location.reload();
        else alert(await err(res));
    });

    // ---- storage limits ----
    const storage = document.getElementById('storage-form');
    let storageFor = null;
    function openStorage(id, email, own) {
        storageFor = id;
        document.getElementById('storage-for').textContent = email;
        document.getElementById('storage-error').hidden = true;
        storage.kind.value = own === '' ? 'everyone' : own === '0' ? 'none' : 'own';
        storage.gb.value = Number(own) > 0 ? +(own / 1024).toFixed(2) : '';
        document.getElementById('storage-dialog').showModal();
    }
    storage.gb.addEventListener('focus', () => { storage.kind.value = 'own'; });
    storage.addEventListener('submit', async e => {
        e.preventDefault();
        const kind = storage.kind.value, mb = Math.round(Number(storage.gb.value) * 1024);
        const error = document.getElementById('storage-error');
        if (kind === 'own' && !(mb > 0)) { error.textContent = 'Enter how many gigabytes.'; error.hidden = false; return; }
        const res = await folio.api(`/api/admin/users/${storageFor}/storage`, json('PUT', { mb: kind === 'everyone' ? null : kind === 'none' ? 0 : mb }));
        if (res.ok) { location.reload(); return; }
        error.textContent = await err(res);
        error.hidden = false;
    });

    // ---- limits and security ----
    const limitsState = document.getElementById('limits-state'), limit = document.getElementById('set-storage'), twoFactor = document.getElementById('admin-2fa');
    const say = (text, bad) => { limitsState.textContent = text; limitsState.className = `small mt-2 mb-0 text-${bad ? 'danger' : 'success'}`; };
    let saved = null;
    const fill = s => { saved = s; limit.value = +(s.storageLimitMb / 1024).toFixed(2); twoFactor.checked = s.adminTwoFactor; };
    folio.api('/api/admin/settings').then(async res => { if (res.ok) fill(await res.json()); });
    async function save(change, done) {
        const res = await folio.api('/api/admin/settings', json('PUT', change));
        const body = await res.json().catch(() => ({}));
        if (res.ok) { fill(body); say(done); return; }
        if (saved) fill(saved);
        say(body.error ?? `Server answered ${res.status}`, true);
        if (body.setup) { const a = document.createElement('a'); a.href = body.setup; a.textContent = 'Set it up'; limitsState.append(' ', a); }
    }
    limit.addEventListener('change', () => save({ storageLimitMb: Math.max(0, Math.round(Number(limit.value) * 1024)) }, 'Saved. Reload to see it in the list above.'));
    twoFactor.addEventListener('change', () => save({ adminTwoFactor: twoFactor.checked }, 'Saved.'));

    // ---- invites ----
    const invites = document.getElementById('invites'), inviteForm = document.getElementById('invite-form'), made = document.getElementById('invite-made');
    const day = iso => new Date(iso).toLocaleDateString(undefined, { dateStyle: 'medium' });
    async function loadInvites() {
        const res = await folio.api('/api/admin/invites');
        if (!res.ok) return;
        invites.replaceChildren(...(await res.json()).map(i => {
            const li = document.createElement('li');
            const what = document.createElement('span');
            const over = !i.usedAt && new Date(i.expiresAt) < new Date();
            what.textContent = (i.note ?? 'Invite') + ' · ';
            const status = document.createElement('span');
            status.className = 'text-muted';
            status.textContent = i.usedAt ? `used by ${i.usedBy ?? 'someone'} on ${day(i.usedAt)}` : over ? `expired on ${day(i.expiresAt)}` : `not used yet, works until ${day(i.expiresAt)}`;
            const remove = document.createElement('button');
            remove.className = 'btn btn-link btn-sm p-0';
            remove.textContent = i.usedAt || over ? 'Remove' : 'Take back';
            remove.addEventListener('click', async () => { await folio.api(`/api/admin/invites/${i.id}`, { method: 'DELETE' }); loadInvites(); });
            li.append(what, status, remove);
            return li;
        }));
    }
    loadInvites();
    document.querySelector('[data-open="new-invite"]').addEventListener('click', () => {
        inviteForm.reset(); inviteForm.hidden = false; made.hidden = true;
        document.getElementById('invite-error').hidden = true;
    });
    inviteForm.addEventListener('submit', async e => {
        e.preventDefault();
        const res = await folio.api('/api/admin/invites', json('POST', { note: inviteForm.note.value, days: Number(inviteForm.days.value) }));
        if (!res.ok) { const p = document.getElementById('invite-error'); p.textContent = await err(res); p.hidden = false; return; }
        const link = document.getElementById('invite-link');
        link.value = location.origin + (await res.json()).path;
        inviteForm.hidden = true; made.hidden = false;
        link.select();
        loadInvites();
    });
    document.getElementById('copy-invite').addEventListener('click', async e => {
        const link = document.getElementById('invite-link');
        link.select();
        // The clipboard needs https; over plain http the link stays selected to copy by hand.
        try { await navigator.clipboard.writeText(link.value); e.target.textContent = 'Copied'; } catch { e.target.textContent = 'Press Ctrl+C'; }
    });

    document.getElementById('copy-temp').addEventListener('click', async () => {
        try { await navigator.clipboard.writeText(document.getElementById('temp-value').textContent); } catch { }
    });
})();
