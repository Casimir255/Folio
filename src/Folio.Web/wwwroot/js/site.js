// Shared helpers. Every write to the API carries the antiforgery token from the page.
window.folio = {
    csrf() {
        return document.querySelector('meta[name="csrf-token"]')?.content ?? '';
    },
    async api(url, options = {}) {
        const headers = new Headers(options.headers || {});
        const method = (options.method || 'GET').toUpperCase();
        if (method !== 'GET' && method !== 'HEAD') headers.set('X-CSRF-TOKEN', folio.csrf());
        const res = await fetch(url, { credentials: 'same-origin', ...options, headers });
        if (res.status === 401) {
            location.href = '/Identity/Account/Login?ReturnUrl=' + encodeURIComponent(location.pathname + location.search);
            throw new Error('Signed out');
        }
        return res;
    }
};

// Add to / remove from a shelf with a checkbox (library menu and book page).
document.addEventListener('change', async e => {
    const box = e.target.closest('[data-shelf-toggle]');
    if (!box) return;
    const res = await folio.api(`/api/shelves/${box.dataset.shelfToggle}/books/${box.dataset.book}`, { method: box.checked ? 'PUT' : 'DELETE' });
    if (!res.ok) box.checked = !box.checked;
});

document.querySelectorAll('dialog [data-close]').forEach(b => b.addEventListener('click', () => b.closest('dialog').close()));
