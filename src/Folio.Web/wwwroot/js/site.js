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
