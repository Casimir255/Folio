// Background jobs & local AI admin page.
(() => {
    const $ = id => document.getElementById(id);
    const body = $('jobs-body');
    if (!body) return;
    let paused = false;

    const size = b => b >= 1073741824 ? `${(b / 1073741824).toFixed(2)} GB` : `${Math.round(b / 1048576)} MB`;
    const ago = iso => {
        if (!iso) return '';
        const s = (Date.now() - new Date(iso)) / 1000;
        return s < 60 ? 'just now' : s < 3600 ? `${Math.round(s / 60)} min ago` : s < 86400 ? `${Math.round(s / 3600)} h ago` : new Date(iso).toLocaleDateString();
    };
    const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };
    async function post(url, opts = {}) {
        const res = await folio.api(url, { method: 'POST', ...opts });
        if (!res.ok) { const e = await res.json().catch(() => ({})); folio.toast?.(e.error ?? e.detail ?? `Failed (${res.status})`) ?? alertless(e.error); }
        return res;
    }
    function alertless(msg) { $('ai-state').textContent = msg ?? 'Something went wrong.'; }

    const STATUS = { queued: 'Waiting', running: 'Running', done: 'Done', failed: 'Failed', canceled: 'Canceled' };

    async function loadJobs() {
        const res = await folio.api('/api/admin/jobs');
        if (!res.ok) return;
        const data = await res.json();
        paused = data.paused;
        $('jobs-pause').textContent = paused ? 'Resume' : 'Pause all';
        $('jobs-pause').classList.toggle('btn-warning', paused);
        const c = data.counts;
        $('jobs-summary').textContent = `${c.running} running · ${c.queued} waiting${paused ? ' · paused' : data.held ? ` · ${data.held[0].toLowerCase()}${data.held.slice(1)}` : ''}${c.failed ? ` · ${c.failed} failed` : ''}`;
        body.replaceChildren();
        if (!data.jobs.length) { const tr = el('tr'); const td = el('td', 'text-muted', 'Nothing yet.'); td.colSpan = 5; tr.append(td); body.append(tr); }
        for (const j of data.jobs) {
            const tr = el('tr');
            tr.dataset.job = j.id;
            const what = el('td'); what.append(el('strong', null, j.title), el('div', 'small text-muted', ago(j.finishedAt ?? j.startedAt ?? j.createdAt)));
            const book = el('td', null, j.bookTitle ?? '—');
            const status = el('td'); status.append(el('span', `pill job-${j.status}`, STATUS[j.status] ?? j.status));
            const prog = el('td');
            if (j.status === 'running' || (j.status === 'queued' && j.progress > 0)) {
                const bar = el('div', 'job-bar'); const fill = el('div'); fill.style.width = `${Math.round(j.progress * 100)}%`; bar.append(fill);
                prog.append(bar);
            }
            if (j.message && j.status !== 'done') prog.append(el('div', 'small text-muted', j.message));
            if (j.error && j.status === 'failed') prog.append(el('div', 'small text-danger', j.error));
            const actions = el('td', 'text-end');
            if (j.status === 'queued' || j.status === 'running') {
                if (j.status === 'queued' && data.held && !paused) { const now = el('button', 'btn btn-sm btn-light me-1', 'Run now'); now.dataset.act = 'run-now'; actions.append(now); }
                const b = el('button', 'btn btn-sm btn-light', 'Cancel'); b.dataset.act = 'cancel'; actions.append(b);
            } else {
                const b = el('button', 'btn btn-sm btn-light', 'Run again'); b.dataset.act = 'rerun'; actions.append(b);
            }
            tr.append(what, book, status, prog, actions);
            body.append(tr);
        }
    }
    body.addEventListener('click', async e => {
        const btn = e.target.closest('button[data-act]');
        if (!btn) return;
        const id = btn.closest('tr').dataset.job;
        btn.disabled = true;
        await post(`/api/admin/jobs/${id}/${btn.dataset.act}`);
        loadJobs();
    });
    $('jobs-pause').addEventListener('click', async () => { await post(`/api/admin/jobs/${paused ? 'resume' : 'pause'}`); loadJobs(); });
    $('jobs-index-all').addEventListener('click', async () => { await post('/api/admin/jobs/index-all'); loadJobs(); });
    $('jobs-clear').addEventListener('click', async () => { await folio.api('/api/admin/jobs/finished', { method: 'DELETE' }); loadJobs(); });

    // ---- AI ----
    async function loadAi(status) {
        const s = status ?? await (await folio.api('/api/admin/ai')).json();
        $('ai-enabled').checked = s.enabled;
        if (document.activeElement !== $('ai-url')) $('ai-url').value = s.modelUrl;
        if (document.activeElement !== $('ai-gpu')) $('ai-gpu').value = s.gpuLayers;
        if (document.activeElement !== $('ai-threads')) $('ai-threads').value = s.threads;
        $('ai-threads-help').textContent = `0 lets Folio choose. This server has ${s.processors}.`;
        $('ai-onadd').checked = s.summarizeOnAdd;
        showControls(s);
        const d = s.download;
        let text;
        if (s.downloaded) text = `✓ ${s.modelName} is downloaded (${size(s.modelBytes)}).`;
        else if (d && (d.status === 'running' || d.status === 'queued')) text = `Downloading ${s.modelName}… ${d.message ?? ''}`;
        else if (d && d.status === 'failed') text = `The download failed: ${d.error}`;
        else text = `${s.modelName} isn't downloaded yet.`;
        text += s.enabled ? ' AI is on.' : ' AI is off.';
        if (s.summaries) text += ` ${s.summaries} chapter summaries saved across ${s.summarizedBooks} book${s.summarizedBooks === 1 ? '' : 's'}.`;
        // Only models that were scored on it are asked who is speaking; any other leaves that to the clues in the text.
        const picks = s.speakerPicks && s.features.speakers;
        if (picks && !s.speakerModel) text += ' This model writes recaps and summaries, but it isn\u2019t asked who is speaking: that needs Qwen3.5 2B.';
        $('ai-state').textContent = text;
        $('ai-suggest').hidden = !picks || s.speakerModel || s.modelUrl === s.suggestedModelUrl;
        $('ai-suggest').dataset.url = s.suggestedModelUrl;
        $('ai-download').hidden = s.downloaded;
        $('ai-test').disabled = !s.downloaded || !s.enabled;
        $('ai-summarize-all').disabled = !s.downloaded || !s.enabled || (!s.features.speakers && !s.features.summaries);
    }
    // Measured on 28 novels with every speaker marked by hand: [share of lines voiced, share of those right].
    const MEASURED = { 70: [60, 93.8], 80: [54, 95.4], 85: [51, 96.1], 90: [47, 96.8], 95: [40, 97.7] };
    const zone = Intl.DateTimeFormat().resolvedOptions().timeZone;
    function showCutoff(v) {
        $('ai-cutoff-value').textContent = `${v}%`;
        const m = MEASURED[v];
        $('ai-cutoff-help').textContent = (m ? `In our test novels, about ${m[0]}% of lines got a character's voice, and ${m[1]}% of those were right.`
            : v < 70 ? 'More lines get a voice than at 70%, with more mistakes. Not measured.' : 'Between the measured 70% and 80%.') + (v === 85 ? ' This is the usual setting.' : '');
    }
    function showControls(s) {
        document.querySelectorAll('[data-feature]').forEach(b => { b.checked = s.features[b.dataset.feature]; b.disabled = !s.enabled; });
        // The model's picks are part of finding speakers, so the box follows that switch.
        $('ai-picks').checked = s.speakerPicks;
        $('ai-picks').disabled = !s.enabled || !s.features.speakers;
        $('ai-hours-on').checked = s.hoursOn;
        for (const [id, v] of [['ai-hours-start', s.hoursStart], ['ai-hours-end', s.hoursEnd]]) { if (document.activeElement !== $(id)) $(id).value = v; $(id).disabled = !s.hoursOn; }
        $('ai-hours-zone').textContent = `Time zone: ${(s.hoursOn && s.timeZone || zone).replaceAll('_', ' ')}`;
        $('ai-listening').checked = s.pauseWhileListening;
        $('ai-hours-state').textContent = s.held ?? '';
        if (document.activeElement !== $('ai-cutoff') || !$('ai-cutoff').matches(':active')) { $('ai-cutoff').value = s.speakerCutoff; showCutoff(s.speakerCutoff); }
    }
    document.querySelectorAll('[data-feature]').forEach(b => b.addEventListener('change', () => saveAi({ features: { [b.dataset.feature]: b.checked } })));
    const saveHours = () => { if ($('ai-hours-start').value && $('ai-hours-end').value) saveAi({ hoursOn: $('ai-hours-on').checked, hoursStart: $('ai-hours-start').value, hoursEnd: $('ai-hours-end').value, timeZone: zone }); };
    ['ai-hours-on', 'ai-hours-start', 'ai-hours-end'].forEach(id => $(id).addEventListener('change', saveHours));
    $('ai-listening').addEventListener('change', () => saveAi({ pauseWhileListening: $('ai-listening').checked }));
    $('ai-cutoff').addEventListener('input', () => showCutoff(Number($('ai-cutoff').value)));
    $('ai-cutoff').addEventListener('change', () => saveAi({ speakerCutoff: Number($('ai-cutoff').value) }));

    async function saveAi(patch) {
        const res = await folio.api('/api/admin/ai', { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(patch) });
        if (!res.ok) { const e = await res.json().catch(() => ({})); $('ai-state').textContent = e.error ?? 'Could not save.'; return; }
        loadAi(await res.json());
        loadJobs();
    }
    $('ai-enabled').addEventListener('change', () => saveAi({ enabled: $('ai-enabled').checked }));
    $('ai-onadd').addEventListener('change', () => saveAi({ summarizeOnAdd: $('ai-onadd').checked }));
    $('ai-picks').addEventListener('change', () => saveAi({ speakerPicks: $('ai-picks').checked }));
    $('ai-form').addEventListener('submit', e => { e.preventDefault(); saveAi({ modelUrl: $('ai-url').value.trim(), gpuLayers: Number($('ai-gpu').value || 0), threads: Number($('ai-threads').value || 0) }); });
    $('ai-suggest').addEventListener('click', () => saveAi({ modelUrl: $('ai-suggest').dataset.url }));
    $('ai-download').addEventListener('click', async () => { await post('/api/admin/ai/download'); loadAi(); loadJobs(); });
    $('ai-summarize-all').addEventListener('click', async () => { await post('/api/admin/jobs/summarize-all'); loadJobs(); });
    $('ai-reset-speakers').addEventListener('click', () => { $('ai-reset-speakers-confirm').hidden = false; });
    $('ai-reset-speakers-no').addEventListener('click', () => { $('ai-reset-speakers-confirm').hidden = true; });
    $('ai-reset-speakers-yes').addEventListener('click', async () => {
        $('ai-reset-speakers-confirm').hidden = true;
        await post('/api/admin/jobs/reset-speakers');
        $('ai-state').textContent = 'Cleared the characters and speakers of every book. They are being found again in the background.';
        loadJobs();
    });
    $('ai-test').addEventListener('click', async () => {
        $('ai-state').textContent = 'Asking the model… (the first time loads it into memory, which can take a little while)';
        $('ai-test').disabled = true;
        const res = await folio.api('/api/admin/ai/test', { method: 'POST' });
        const r = await res.json().catch(() => ({}));
        $('ai-state').textContent = res.ok ? `“${r.reply}” (${r.seconds} s)` : (r.error ?? r.detail ?? 'The model could not run.');
        $('ai-test').disabled = false;
    });

    loadJobs(); loadAi();
    setInterval(() => { if (!document.hidden) { loadJobs(); if (!$('ai-state').textContent.startsWith('Asking')) loadAi(); } }, 2500);
})();
