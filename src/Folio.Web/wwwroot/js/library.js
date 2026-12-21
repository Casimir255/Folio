(() => {
    const input = document.getElementById('file-input');
    const status = document.getElementById('upload-status');
    const dropzone = document.getElementById('dropzone');
    const search = document.getElementById('search');

    function show(html) {
        status.hidden = false;
        status.innerHTML = html;
    }

    function escapeHtml(s) {
        return String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
    }

    async function upload(files) {
        files = [...files].filter(f => f.name.toLowerCase().endsWith('.epub'));
        if (files.length === 0) {
            show('<span class="text-danger">Only .epub files can be added for now.</span>');
            return;
        }
        show(`Adding ${files.length} book${files.length > 1 ? 's' : ''}…`);

        const results = [];
        // One request per file keeps each upload small and lets progress show as it goes.
        for (const [i, file] of files.entries()) {
            show(`Adding ${i + 1} of ${files.length}: ${escapeHtml(file.name)}…`);
            const form = new FormData();
            form.append('files', file, file.name);
            try {
                const res = await folio.api('/api/books', { method: 'POST', body: form });
                if (!res.ok) {
                    results.push({ fileName: file.name, status: 'Rejected', error: `Server answered ${res.status}` });
                    continue;
                }
                results.push(...await res.json());
            } catch (e) {
                results.push({ fileName: file.name, status: 'Rejected', error: e.message });
            }
        }

        const added = results.filter(r => r.status === 'Added').length;
        const problems = results.filter(r => r.status !== 'Added');
        let html = `<strong>${added} added.</strong>`;
        if (problems.length) {
            html += '<ul class="mb-0 mt-1">' + problems.map(p =>
                `<li>${escapeHtml(p.fileName)}: ${escapeHtml(p.error ?? p.status)}</li>`).join('') + '</ul>';
        }
        show(html);
        if (added > 0) setTimeout(() => location.reload(), problems.length ? 2500 : 600);
    }

    input?.addEventListener('change', () => upload(input.files));

    let dragDepth = 0;
    window.addEventListener('dragenter', e => {
        if (![...e.dataTransfer.types].includes('Files')) return;
        dragDepth++;
        dropzone.hidden = false;
    });
    window.addEventListener('dragleave', () => {
        if (--dragDepth <= 0) { dragDepth = 0; dropzone.hidden = true; }
    });
    window.addEventListener('dragover', e => e.preventDefault());
    window.addEventListener('drop', e => {
        e.preventDefault();
        dragDepth = 0;
        dropzone.hidden = true;
        if (e.dataTransfer.files.length) upload(e.dataTransfer.files);
    });

    search?.addEventListener('input', () => {
        const q = search.value.trim().toLowerCase();
        document.querySelectorAll('.book').forEach(el => {
            el.hidden = q !== '' && !el.dataset.search.includes(q);
        });
    });

    document.addEventListener('click', async e => {
        const btn = e.target.closest('[data-delete]');
        if (!btn) return;
        if (!confirm(`Remove "${btn.dataset.title}" from your library? The file will be deleted from the server.`)) return;
        const res = await folio.api(`/api/books/${btn.dataset.delete}`, { method: 'DELETE' });
        if (res.ok) btn.closest('.book').remove();
        else alert('Could not remove the book.');
    });
})();
