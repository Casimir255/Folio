(() => {
    const input = document.getElementById('file-input');
    const status = document.getElementById('upload-status');
    const dropzone = document.getElementById('dropzone');
    const accepted = ['.epub', '.pdf', '.cbz'];
    const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

    function show(html) {
        if (!status) return;
        status.hidden = false;
        status.innerHTML = html;
    }

    async function upload(files) {
        files = [...files].filter(f => accepted.some(ext => f.name.toLowerCase().endsWith(ext)));
        if (files.length === 0) {
            show('<span class="text-danger">Folio reads EPUB, PDF and CBZ files.</span>');
            return;
        }
        const results = [];
        for (const [i, file] of files.entries()) {
            show(`Adding ${i + 1} of ${files.length}: ${esc(file.name)}…`);
            const form = new FormData();
            form.append('files', file, file.name);
            try {
                const res = await folio.api('/api/books', { method: 'POST', body: form });
                if (!res.ok) { results.push({ fileName: file.name, status: 'Rejected', error: `Server answered ${res.status}` }); continue; }
                results.push(...await res.json());
            } catch (e) {
                results.push({ fileName: file.name, status: 'Rejected', error: e.message });
            }
        }
        const added = results.filter(r => r.status === 'Added').length;
        const problems = results.filter(r => r.status !== 'Added');
        let html = `<strong>${added} added.</strong>`;
        if (problems.length) html += '<ul class="mb-0 mt-1">' + problems.map(p => `<li>${esc(p.fileName)}: ${esc(p.error ?? p.status)}</li>`).join('') + '</ul>';
        show(html);
        if (added > 0) setTimeout(() => location.reload(), problems.length ? 2500 : 600);
    }

    input?.addEventListener('change', () => upload(input.files));

    if (dropzone) {
        let depth = 0;
        window.addEventListener('dragenter', e => {
            if (![...e.dataTransfer.types].includes('Files')) return;
            depth++;
            dropzone.hidden = false;
        });
        window.addEventListener('dragleave', e => {
            if (![...e.dataTransfer.types].includes('Files')) return;
            if (--depth <= 0) { depth = 0; dropzone.hidden = true; }
        });
        window.addEventListener('dragover', e => { if ([...e.dataTransfer.types].includes('Files')) e.preventDefault(); });
        window.addEventListener('drop', e => {
            if (!e.dataTransfer.files.length) return;
            e.preventDefault();
            depth = 0;
            dropzone.hidden = true;
            upload(e.dataTransfer.files);
        });
    }

    document.querySelectorAll('.nav-select').forEach(sel => sel.addEventListener('change', () => { location.href = sel.value; }));

    document.addEventListener('click', async e => {
        const btn = e.target.closest('[data-delete]');
        if (!btn) return;
        if (!confirm(`Remove "${btn.dataset.title}" from your library? The file, its notes and highlights will be deleted.`)) return;
        const res = await folio.api(`/api/books/${btn.dataset.delete}`, { method: 'DELETE' });
        if (!res.ok) { alert('Could not remove the book.'); return; }
        if (btn.closest('.book')) btn.closest('.book').remove();
        else location.href = '/';
    });
})();

