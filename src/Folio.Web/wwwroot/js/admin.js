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

    // ---- narration ----
    const ttsForm = document.getElementById('tts-form');
    if (ttsForm) {
        const state = document.getElementById('tts-state');
        const voiceSel = document.getElementById('tts-voice');
        const sample = document.getElementById('tts-sample');
        const sizeText = b => b > 1048576 ? `${(b / 1048576).toFixed(1)} MB` : `${Math.round(b / 1024)} KB`;
        const showStatus = (status, url) => {
            voiceSel.replaceChildren();
            if (status.available) {
                for (const v of status.voices) {
                    const o = document.createElement('option');
                    o.value = v.id;
                    o.textContent = `${v.name} · ${v.language}${v.gender ? ', ' + v.gender : ''}`;
                    voiceSel.appendChild(o);
                }
                voiceSel.value = status.defaultVoice;
                voiceSel.disabled = sample.disabled = false;
                const hiddenCount = status.hiddenVoices?.length ?? 0;
                state.textContent = `✓ Connected. ${status.voices.length - hiddenCount} of ${status.voices.length} voices on.`;
                showVoices(status);
                state.className = 'small mt-2 mb-0 text-success';
            } else {
                const o = document.createElement('option');
                o.textContent = 'Connect Kokoro to see its voices';
                voiceSel.appendChild(o);
                voiceSel.disabled = sample.disabled = true;
                state.textContent = url ? (status.problem ?? 'Kokoro is not answering.') : 'Off: readers use their device voices.';
                state.className = 'small mt-2 mb-0 ' + (url ? 'text-danger' : 'text-muted');
            }
        };
        // Which voices readers get: a tick list grouped by language.
        const voicesBox = document.getElementById('tts-voices');
        let hidden = new Set(), allVoices = [], saveTimer;
        function saveHidden() {
            clearTimeout(saveTimer);
            saveTimer = setTimeout(async () => {
                const res = await folio.api('/api/admin/tts', json('PUT', { hiddenVoices: [...hidden] }));
                if (res.ok) {
                    const st = await res.json();
                    state.textContent = `✓ Connected. ${st.voices.length - (st.hiddenVoices?.length ?? 0)} of ${st.voices.length} voices on.`;
                }
            }, 500);
            document.getElementById('tts-voices-count').textContent = `(${allVoices.length - hidden.size} of ${allVoices.length} on)`;
        }
        function showVoices(status) {
            allVoices = status.voices;
            hidden = new Set(status.hiddenVoices ?? []);
            voicesBox.hidden = false;
            const list = document.getElementById('tts-voices-list');
            list.replaceChildren();
            const byLang = new Map();
            for (const v of allVoices) { if (!byLang.has(v.language)) byLang.set(v.language, []); byLang.get(v.language).push(v); }
            for (const [lang, voices] of byLang) {
                const group = document.createElement('fieldset');
                group.className = 'tts-voice-group';
                const legend = document.createElement('legend');
                legend.textContent = lang;
                group.append(legend);
                for (const v of voices) {
                    const label = document.createElement('label');
                    label.className = 'form-check form-check-inline small';
                    const box = document.createElement('input');
                    box.type = 'checkbox'; box.className = 'form-check-input'; box.dataset.voice = v.id; box.checked = !hidden.has(v.id);
                    box.addEventListener('change', () => { box.checked ? hidden.delete(v.id) : hidden.add(v.id); saveHidden(); });
                    const span = document.createElement('span');
                    span.className = 'form-check-label';
                    span.textContent = `${v.name}${v.gender ? ` (${v.gender[0]})` : ''}`;
                    label.append(box, span);
                    group.append(label);
                }
                list.append(group);
            }
            const quick = document.getElementById('tts-voices-quick');
            quick.replaceChildren();
            const button = (text, fn) => { const b = document.createElement('button'); b.type = 'button'; b.className = 'btn btn-light btn-sm'; b.textContent = text; b.addEventListener('click', () => { fn(); showVoices({ voices: allVoices, hiddenVoices: [...hidden] }); saveHidden(); }); quick.append(b); };
            button('All on', () => hidden.clear());
            for (const lang of byLang.keys()) button(`Only ${lang}`, () => { hidden = new Set(allVoices.filter(v => v.language !== lang).map(v => v.id)); });
            document.getElementById('tts-voices-count').textContent = `(${allVoices.length - hidden.size} of ${allVoices.length} on)`;
        }

        (async () => {
            const res = await folio.api('/api/admin/tts');
            if (!res.ok) return;
            const cfg = await res.json();
            ttsForm.kokoroUrl.value = cfg.kokoroUrl ?? '';
            document.getElementById('tts-cache').textContent = `Now: ${cfg.cacheFiles} clips, ${sizeText(cfg.cacheBytes)}.`;
            state.textContent = cfg.kokoroUrl ? 'Checking Kokoro…' : '';
            const test = await folio.api('/api/admin/tts/test', { method: 'POST' });
            if (test.ok) showStatus(await test.json(), cfg.kokoroUrl);
        })();
        ttsForm.addEventListener('submit', async e => {
            e.preventDefault();
            state.textContent = 'Checking Kokoro…';
            state.className = 'small mt-2 mb-0 text-muted';
            const res = await folio.api('/api/admin/tts', json('PUT', { kokoroUrl: ttsForm.kokoroUrl.value }));
            if (!res.ok) { state.textContent = await err(res); state.className = 'small mt-2 mb-0 text-danger'; return; }
            showStatus(await res.json(), ttsForm.kokoroUrl.value.trim());
        });
        voiceSel.addEventListener('change', () => folio.api('/api/admin/tts', json('PUT', { defaultVoice: voiceSel.value })));
        let player;
        sample.addEventListener('click', async () => {
            sample.disabled = true;
            sample.textContent = 'Making a sample…';
            const res = await folio.api('/api/tts/speech', json('POST', { text: 'Once upon a time, in a library at the end of the lane, the books began to read themselves aloud.', voice: voiceSel.value }));
            sample.disabled = false;
            sample.textContent = '▶ Hear it';
            if (!res.ok) { state.textContent = 'That voice could not make a sample.'; state.className = 'small mt-2 mb-0 text-danger'; return; }
            player?.pause();
            player = new Audio(URL.createObjectURL(await res.blob()));
            player.play();
        });
        document.getElementById('tts-clear').addEventListener('click', async () => {
            const res = await folio.api('/api/admin/tts/cache', { method: 'DELETE' });
            if (res.ok) document.getElementById('tts-cache').textContent = 'Now: 0 clips, 0 KB.';
        });
    }
})();
