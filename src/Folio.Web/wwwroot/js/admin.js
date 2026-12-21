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

    document.getElementById('backup-now').addEventListener('click', async e => {
        e.target.disabled = true;
        e.target.textContent = 'Backing up…';
        const res = await folio.api('/api/admin/backups', { method: 'POST' });
        if (res.ok) location.reload();
        else { alert(await err(res)); e.target.disabled = false; }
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

    document.getElementById('copy-temp').addEventListener('click', async () => {
        try { await navigator.clipboard.writeText(document.getElementById('temp-value').textContent); } catch { }
    });
})();
