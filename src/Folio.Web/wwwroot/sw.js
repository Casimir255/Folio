// Folio service worker: makes the app installable and lets saved books open without a connection.
const STATIC = 'folio-static-v1';
const BOOKS = 'folio-books-v1';   // filled by offline.js when you save a book for offline reading
const PAGES = 'folio-pages-v1';   // recently visited pages, for a basic offline fallback

self.addEventListener('install', event => {
    event.waitUntil(caches.open(STATIC).then(c => c.addAll(['/offline.html', '/icons/icon-192.png'])).then(() => self.skipWaiting()));
});

self.addEventListener('activate', event => {
    const keep = [STATIC, BOOKS, PAGES];
    event.waitUntil(caches.keys().then(keys => Promise.all(keys.filter(k => !keep.includes(k)).map(k => caches.delete(k)))).then(() => self.clients.claim()));
});

const isStatic = url => /^\/(lib|js|css|icons)\//.test(url.pathname) || url.pathname === '/manifest.webmanifest' || url.pathname === '/favicon.ico';
const isBookAsset = url => /^\/api\/books\/[0-9a-f-]{36}\/(file|cover|pages(\/\d+)?)$/i.test(url.pathname);
const isBookData = url => /^\/api\/books\/[0-9a-f-]{36}\/(progress|annotations)$/i.test(url.pathname);

self.addEventListener('fetch', event => {
    const req = event.request;
    if (req.method !== 'GET') return;
    const url = new URL(req.url);
    if (url.origin !== location.origin) return;

    if (isStatic(url)) {
        // Serve fast from cache, refresh in the background.
        event.respondWith(caches.open(STATIC).then(async cache => {
            const hit = await cache.match(req);
            const fresh = fetch(req).then(res => { if (res.ok) cache.put(req, res.clone()); return res; }).catch(() => hit);
            return hit || fresh;
        }));
        return;
    }

    if (isBookAsset(url)) {
        // Saved book files never change, so use the saved copy when there is one.
        event.respondWith(caches.match(req, { cacheName: BOOKS }).then(hit => hit || fetch(req)));
        return;
    }

    if (/^\/api\/me\/fonts\/[0-9a-f-]{36}$/i.test(url.pathname)) {
        // Your own reading fonts never change either; keep them so saved books look right offline.
        event.respondWith(caches.open(BOOKS).then(async cache => await cache.match(req)
            || fetch(req).then(res => { if (res.ok) cache.put(req, res.clone()); return res; })));
        return;
    }

    if (isBookData(url)) {
        // Fresh when online; the last saved copy when offline.
        event.respondWith(fetch(req).then(res => {
            if (res.ok) caches.open(BOOKS).then(async c => { if (await c.match(`/api/books/${url.pathname.split('/')[3]}/file`)) c.put(req, res.clone()); });
            return res.clone();
        }).catch(() => caches.match(req, { cacheName: BOOKS }).then(hit => hit || Response.json([], { status: 503 }))));
        return;
    }

    if (req.mode === 'navigate') {
        event.respondWith(fetch(req).then(res => {
            if (res.ok && !res.redirected) { const copy = res.clone(); caches.open(PAGES).then(c => c.put(req, copy)); }
            return res;
        }).catch(async () =>
            (await caches.match(req, { cacheName: BOOKS })) || (await caches.match(req, { cacheName: PAGES })) || caches.match('/offline.html')));
    }
});
