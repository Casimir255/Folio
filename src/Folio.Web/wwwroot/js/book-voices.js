// The "Listening voices" section on a book's page: the same editor as the reader's 🎭 panel.
(() => {
    const section = document.getElementById('book-voices');
    const body = document.getElementById('book-voices-body');
    if (!section || !body) return;
    const bookId = document.querySelector('.details')?.dataset.book;
    const format = section.dataset.format;
    const lang = (section.dataset.language || document.documentElement.lang || 'en').slice(0, 2).toLowerCase();

    let toastTimer;
    function toast(text) {
        let t = document.getElementById('voices-toast');
        if (!t) { t = document.createElement('div'); t.id = 'voices-toast'; t.className = 'voices-toast'; t.setAttribute('role', 'status'); section.append(t); }
        t.textContent = text; t.hidden = false;
        clearTimeout(toastTimer); toastTimer = setTimeout(() => { t.hidden = true; }, 2500);
    }

    // EPUBs can be scanned for characters right here; PDFs are scanned in the reader.
    let epub = null;
    async function scan(onProgress) {
        if (!epub) {
            const res = await folio.api(`/api/books/${bookId}/file`);
            if (!res.ok) throw new Error(`Server answered ${res.status}`);
            epub = ePub(await res.arrayBuffer());
            await epub.ready;
        }
        return FolioSpeakers.scanEpub(epub, onProgress);
    }

    async function start() {
        const [server, , cast] = await Promise.all([FolioVoices.server(), FolioVoices.getDefaults(), FolioVoices.getCast(bookId)]);
        const list = await FolioVoices.options(lang);
        if (!list.length) {
            body.replaceChildren(Object.assign(document.createElement('p'), { className: 'small text-muted', textContent: 'No voices yet: an admin can connect Kokoro on the admin page, or use a browser with built-in voices.' }));
            return;
        }
        FolioVoices.editor(body, {
            cast, bookId, list, serverDefault: server.defaultVoice, lang, toast,
            save: () => FolioVoices.saveCast(bookId, cast, () => toast("Couldn't save the voices.")),
            scan: format === 'Epub' && window.ePub ? scan : null,
        });
    }
    start();
    // Device voices can arrive late.
    window.speechSynthesis?.addEventListener?.('voiceschanged', () => { if (!body.querySelector('select:focus')) start(); }, { once: true });
})();
