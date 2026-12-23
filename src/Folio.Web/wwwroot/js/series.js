// Series page: ask Open Library what's missing. Authors page: filter the list.
(() => {
    const check = document.getElementById('series-check');
    check?.addEventListener('click', async () => {
        const state = document.getElementById('series-state');
        check.disabled = true;
        state.textContent = 'Asking Open Library…';
        let problem = 'Open Library didn\'t answer. Try again in a minute.';
        try {
            const res = await folio.api('/api/series/check', {
                method: 'POST', headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ name: document.querySelector('[data-series]').dataset.series }),
            });
            if (res.ok) { location.reload(); return; }
            problem = (await res.json().catch(() => ({}))).error ?? problem;
        } catch { }
        state.textContent = problem;
        check.disabled = false;
    });

    document.getElementById('author-filter')?.addEventListener('input', e => {
        const q = e.target.value.trim().toLowerCase();
        document.querySelectorAll('.author-card').forEach(a => { a.hidden = !a.dataset.name.includes(q); });
    });
})();
