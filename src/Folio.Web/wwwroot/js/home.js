// Home page: the arrows beside each row, and the dialog for choosing and ordering rows.
(() => {
    for (const row of document.querySelectorAll('.home-row')) {
        const strip = row.querySelector('.home-strip'), arrows = row.querySelector('.row-arrows');
        const update = () => {
            arrows.hidden = strip.scrollWidth <= strip.clientWidth + 4;
            arrows.children[0].disabled = strip.scrollLeft < 4;
            arrows.children[1].disabled = strip.scrollLeft + strip.clientWidth > strip.scrollWidth - 4;
        };
        arrows.addEventListener('click', e => {
            const b = e.target.closest('button');
            const smooth = !matchMedia('(prefers-reduced-motion: reduce)').matches;
            if (b) strip.scrollBy({ left: Number(b.dataset.scroll) * strip.clientWidth * 0.85, behavior: smooth ? 'smooth' : 'auto' });
        });
        strip.addEventListener('scroll', update, { passive: true });
        new ResizeObserver(update).observe(strip);
    }

    const dialog = document.getElementById('home-dialog'), list = document.getElementById('home-choices');
    document.getElementById('home-edit')?.addEventListener('click', () => dialog.showModal());
    list.addEventListener('click', e => {
        const b = e.target.closest('[data-move]');
        if (!b) return;
        const li = b.closest('li');
        if (b.dataset.move === '-1') li.previousElementSibling?.before(li); else li.nextElementSibling?.after(li);
        b.focus();
    });
    document.getElementById('home-add-shelf')?.addEventListener('change', e => {
        const option = e.target.selectedOptions[0];
        if (!option.value) return;
        const li = list.lastElementChild.cloneNode(true), name = `Shelf: ${option.textContent}`;
        li.dataset.key = option.value;
        li.querySelector('span').textContent = name;
        li.querySelector('input').checked = true;
        li.querySelector('[data-move="-1"]').setAttribute('aria-label', `Move ${name} up`);
        li.querySelector('[data-move="1"]').setAttribute('aria-label', `Move ${name} down`);
        list.append(li);
        option.remove();
        e.target.value = '';
    });
    document.getElementById('home-save').addEventListener('click', async e => {
        const rows = [...list.children].map(li => ({ key: li.dataset.key, on: li.querySelector('input').checked }));
        const error = document.getElementById('home-error');
        e.target.disabled = true;
        const res = await folio.api('/api/me/home', { method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ rows }) }).catch(() => null);
        if (res?.ok) { location.reload(); return; }
        e.target.disabled = false;
        error.hidden = false;
        error.textContent = 'Could not save that. Try again.';
    });
})();
