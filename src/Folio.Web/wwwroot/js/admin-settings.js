// Server admin → Settings: narration, backups, uploads and email. Number boxes save as they change.
(() => {
    const json = (method, body) => ({ method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
    const err = async res => (await res.json().catch(() => ({}))).error ?? `Server answered ${res.status}`;

    // ---- number boxes: <input data-setting="name"> ----
    const boxes = [...document.querySelectorAll('[data-setting]')];
    const note = (box, text, bad = false) => {
        const row = box.closest('.setting-row');
        let out = row.querySelector('.setting-state');
        if (!out) { out = document.createElement('span'); out.className = 'setting-state'; out.setAttribute('role', 'status'); row.append(out); }
        out.textContent = text;
        out.classList.toggle('text-danger', bad);
    };
    let saved = {};
    const fill = s => { saved = s; for (const b of boxes) if (document.activeElement !== b) b.value = s[b.dataset.setting]; };
    for (const box of boxes) {
        box.addEventListener('change', async () => {
            const name = box.dataset.setting, value = Number(box.value);
            if (box.value.trim() === '' || !Number.isInteger(value)) { box.value = saved[name]; note(box, 'Enter a whole number.', true); return; }
            const res = await folio.api('/api/admin/settings', json('PUT', { [name]: value }));
            if (!res.ok) { note(box, await err(res), true); return; }
            saved = await res.json();
            note(box, 'Saved');
        });
    }

    // ---- email ----
    const email = document.getElementById('email-form'), emailState = document.getElementById('email-state');
    const say = (text, kind = 'muted') => { emailState.textContent = text; emailState.className = `small mt-2 mb-0 text-${kind}`; };
    function fillEmail(s) {
        const m = s.email;
        email.host.value = m.host ?? ''; email.port.value = m.port; email.username.value = m.username ?? ''; email.from.value = m.from ?? '';
        email.password.value = '';
        email.password.placeholder = m.hasPassword ? 'Saved. Type to change it' : '';
        document.getElementById('email-test').disabled = !s.emailConfigured;
        say(s.emailConfigured ? 'Email is on.' : 'Email is off.');
    }
    email.addEventListener('submit', async e => {
        e.preventDefault();
        const body = { host: email.host.value, port: Number(email.port.value || 587), username: email.username.value, from: email.from.value };
        // Left empty, the saved password stays. Turning email off or removing the user name forgets it.
        if (email.password.value) body.password = email.password.value;
        else if (!body.host.trim() || !body.username.trim()) body.password = '';
        const res = await folio.api('/api/admin/settings/email', json('PUT', body));
        if (!res.ok) { say(await err(res), 'danger'); return; }
        const s = await res.json();
        fillEmail(s);
        say(s.emailConfigured ? 'Saved. Send yourself a test to check it.' : 'Saved. Email is off.', 'success');
    });
    document.getElementById('email-test').addEventListener('click', async e => {
        e.target.disabled = true;
        say('Sending…');
        const res = await folio.api('/api/admin/settings/email/test', json('POST', {}));
        if (res.ok) say(`Sent to ${(await res.json()).to}. Check your inbox (and spam).`, 'success');
        else say(await err(res), 'danger');
        e.target.disabled = false;
    });

    (async () => {
        const res = await folio.api('/api/admin/settings');
        if (!res.ok) return;
        const s = await res.json();
        fill(s);
        fillEmail(s);
    })();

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
