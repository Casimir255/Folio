// Shared helpers. Every write to the API carries the antiforgery token from the page.
window.folio = {
    /** Text made safe to put inside HTML. */
    esc: s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c])),
    /** A new element with a class and text. */
    el(tag, cls, text) { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; },
    /** Options for folio.api that send a value as JSON. */
    json: (method, body) => ({ method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }),
    /** The reason the server gave for refusing, or its status. */
    err: async res => (await res.json().catch(() => ({}))).error ?? `Server answered ${res.status}`,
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

// Tell the server the browser's time zone, so reading stats count days the way the reader lives them.
try {
    const tz = Intl.DateTimeFormat().resolvedOptions().timeZone;
    if (tz && !document.cookie.includes(`folio.tz=${encodeURIComponent(tz)}`))
        document.cookie = `folio.tz=${encodeURIComponent(tz)}; path=/; max-age=31536000; samesite=lax`;
} catch { }

if ('serviceWorker' in navigator) navigator.serviceWorker.register('/sw.js').catch(() => { });
(() => {
    const show = () => {
        let b = document.getElementById('offline-banner');
        if (navigator.onLine) { b?.remove(); return; }
        if (b) return;
        b = document.createElement('div');
        b.id = 'offline-banner';
        b.className = 'offline-banner';
        b.textContent = "You're offline. Saved books still open; changes sync when you reconnect.";
        if (!document.body.classList.contains('format-epub') && !document.body.classList.contains('format-pdf') && !document.body.classList.contains('format-cbz')) document.body.appendChild(b);
    };
    window.addEventListener('online', show);
    window.addEventListener('offline', show);
    if (!navigator.onLine) document.addEventListener('DOMContentLoaded', show);
})();
