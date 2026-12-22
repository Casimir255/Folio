// The tag suggestions page: add a tag to the ticked books, and remember a no for the others.
(() => {
    const count = document.getElementById('idea-count');
    const boxes = group => [...group.querySelectorAll('input[type=checkbox]')];

    document.addEventListener('change', e => {
        const group = e.target.closest('.idea-group');
        if (!group) return;
        const n = boxes(group).filter(b => b.checked).length;
        const accept = group.querySelector('[data-accept]');
        accept.textContent = `Tag ${n} ${n === 1 ? 'book' : 'books'}`;
        accept.disabled = n === 0;
    });

    document.addEventListener('click', async e => {
        const group = e.target.closest('.idea-group');
        const accept = e.target.closest('[data-accept]');
        if (!group || !(accept || e.target.closest('[data-refuse]'))) return;
        const add = accept ? boxes(group).filter(b => b.checked).map(b => b.value) : [];
        const dismiss = boxes(group).map(b => b.value).filter(id => !add.includes(id));
        const res = await folio.api('/api/tags/suggestions', {
            method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ name: group.dataset.tag, add, dismiss }),
        });
        if (!res.ok) { alert('Could not save that.'); return; }
        group.remove();
        const left = document.querySelectorAll('.idea-group').length;
        count.textContent = left;
        if (!left) location.reload(); // new tags can lead to new suggestions
    });
})();
