// The reader's look and comfort settings that go beyond a button: presets and your own fonts (kept in your
// account), your own colours, tapping the page to turn it, and the reading ruler.
window.folioLook = (() => {
    const $ = id => document.getElementById(id);
    const { settings, change, esc, toast, format } = FolioReader;
    const json = (method, data) => ({ method, headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(data) });

    // ---- what a preset holds: the look, not how one comic or PDF is zoomed ----
    const LOOK = ['theme', 'customBg', 'customFg', 'customLink', 'fontSize', 'family', 'lineHeight', 'letterSpacing', 'align', 'paragraphs',
        'margin', 'flow', 'columns', 'tapZones', 'ruler'];
    const plain = { customBg: settings.customBg, customFg: settings.customFg, customLink: settings.customLink };
    const BUILT_IN = [
        { name: 'Day', settings: { theme: 'light' } },
        { name: 'Night', settings: { theme: 'black', lineHeight: '1.6' } },
        { name: 'Easy read', settings: { theme: 'sepia', family: 'dyslexic', lineHeight: '1.9', letterSpacing: 4, align: 'left', paragraphs: 'spaced' } },
    ];
    const look = () => Object.fromEntries(LOOK.map(k => [k, settings[k]]));
    const matches = p => Object.entries(p.settings).every(([k, v]) => String(settings[k]) === String(v));
    // Only settings we know, of the type we expect: a preset comes back from the server as plain JSON.
    const clean = s => Object.fromEntries(Object.entries(s ?? {}).filter(([k, v]) => LOOK.includes(k) && (typeof v === 'string' || typeof v === 'number') && String(v).length < 80)
        .map(([k, v]) => {
            if (k in plain) return [k, /^#[0-9a-f]{6}$/i.test(v) ? v : plain[k]];
            if (FolioReader.limits[k]) { const [min, max] = FolioReader.limits[k]; return [k, Math.min(max, Math.max(min, Number(v) || 0))]; }
            return [k, String(v)];
        }));

    let account = { presets: [], last: null }, fonts = [];
    let loaded = false;

    async function readAccount() {
        const res = await folio.api('/api/me/reader');
        if (!res.ok) throw new Error(`Server answered ${res.status}`);
        const a = await res.json();
        account = { presets: Array.isArray(a.presets) ? a.presets.filter(p => p?.name).map(p => ({ name: String(p.name).slice(0, 30), settings: clean(p.settings) })) : [], last: a.last ? clean(a.last) : null };
        loaded = true;
    }
    /** Reads the account again first, so a preset saved on another device meanwhile isn't lost. */
    async function saveAccount(edit) {
        try {
            await readAccount();
            edit(account);
            const res = await folio.api('/api/me/reader', json('PUT', account));
            if (!res.ok) throw new Error();
            return true;
        } catch { return false; }
    }

    FolioReader.beforeOpen(async () => {
        const [, list] = await Promise.allSettled([readAccount(), folio.api('/api/me/fonts').then(r => r.ok ? r.json() : Promise.reject())]);
        // Offline: the fonts this device knew last time still work, from the service worker's copy.
        try {
            if (list.status === 'fulfilled') { fonts = list.value; localStorage.setItem('folio.reader.fonts', JSON.stringify(fonts)); }
            else fonts = JSON.parse(localStorage.getItem('folio.reader.fonts') || '[]');
        } catch { fonts = []; }
        // First time on this device: start with the look used last on another one.
        if (FolioReader.isNewDevice && account.last) change(account.last);
        if (settings.family.startsWith('own:') && !fontFor(settings.family)) change({ family: 'publisher' });
        renderPresets();
        renderFonts();
    });

    let lastTimer;
    FolioReader.onSettings(() => {
        renderPresets();
        renderFonts();
        reflect();
        clearTimeout(lastTimer);
        if (!loaded || JSON.stringify(look()) === JSON.stringify(account.last)) return;
        lastTimer = setTimeout(() => { const l = look(); saveAccount(a => { a.last = l; }); }, 4000);
    });

    // ---- presets ----
    function renderPresets() {
        const box = $('presets');
        const chips = [...BUILT_IN.map(p => ({ ...p, own: false })), ...account.presets.map(p => ({ ...p, own: true }))];
        box.innerHTML = chips.map((p, i) => p.own
            ? `<span class="chip-group"><button type="button" class="chip ${matches(p) ? 'active' : ''}" data-preset="${i}">${esc(p.name)}</button><button type="button" class="chip" data-drop="${esc(p.name)}" aria-label="Remove preset ${esc(p.name)}">×</button></span>`
            : `<button type="button" class="chip ${matches(p) ? 'active' : ''}" data-preset="${i}">${esc(p.name)}</button>`).join('')
            + '<button type="button" class="chip chip-add" id="preset-add">+ Save this look</button>';
        box.onclick = async e => {
            const b = e.target.closest('button');
            if (!b) return;
            if (b.dataset.preset) change(chips[Number(b.dataset.preset)].settings);
            else if (b.id === 'preset-add') { $('preset-form').hidden = false; $('preset-name').focus(); }
            else if (b.dataset.drop) {
                const name = b.dataset.drop;
                if (!await saveAccount(a => { a.presets = a.presets.filter(p => p.name !== name); })) toast('Could not remove that preset.');
                renderPresets();
            }
        };
    }
    $('preset-form').addEventListener('submit', async e => {
        e.preventDefault();
        const name = $('preset-name').value.trim();
        if (!name) return;
        if (BUILT_IN.some(p => p.name.toLowerCase() === name.toLowerCase())) { toast(`${name} comes with Folio. Pick another name.`); return; }
        const mine = { name, settings: look() };
        const ok = await saveAccount(a => {
            const i = a.presets.findIndex(p => p.name.toLowerCase() === name.toLowerCase());
            if (i >= 0) a.presets[i] = mine; else a.presets = [...a.presets, mine].slice(-20);
        });
        toast(ok ? `Saved “${name}”` : 'Could not save that preset.');
        if (ok) { $('preset-form').hidden = true; $('preset-name').value = ''; }
        renderPresets();
    });

    // ---- your own fonts ----
    function fontFor(family) {
        if (!family?.startsWith('own:')) return null;
        const f = fonts.find(x => `own:${x.id}` === family);
        return f ? { family: `folio-${f.id}`, url: `${location.origin}/api/me/fonts/${f.id}` } : null;
    }
    function renderFonts() {
        const box = $('own-fonts');
        box.hidden = !fonts.length;
        box.innerHTML = fonts.map(f => `<span class="chip-group"><button type="button" class="chip ${settings.family === `own:${f.id}` ? 'active' : ''}" data-font="${f.id}">${esc(f.name)}</button><button type="button" class="chip" data-drop="${f.id}" aria-label="Remove font ${esc(f.name)}">×</button></span>`).join('');
    }
    $('own-fonts').addEventListener('click', async e => {
        const b = e.target.closest('button');
        if (!b) return;
        if (b.dataset.font) { change({ family: `own:${b.dataset.font}` }); return; }
        const res = await folio.api(`/api/me/fonts/${b.dataset.drop}`, { method: 'DELETE' });
        if (!res.ok && res.status !== 404) { toast('Could not remove that font.'); return; }
        fonts = fonts.filter(f => f.id !== b.dataset.drop);
        if (settings.family === `own:${b.dataset.drop}`) change({ family: 'publisher' });
        renderFonts();
    });
    $('font-input').addEventListener('change', async e => {
        const file = e.target.files[0];
        e.target.value = '';
        if (!file) return;
        toast('Adding the font…');
        const res = await folio.api(`/api/me/fonts?name=${encodeURIComponent(file.name)}`, { method: 'POST', headers: { 'Content-Type': 'application/octet-stream' }, body: file });
        const body = await res.json().catch(() => ({}));
        if (!res.ok) { toast(body.error ?? 'Could not add that font.'); return; }
        fonts.push(body);
        change({ family: `own:${body.id}` });
        toast(`Added ${body.name}`);
    });

    // ---- your own colours ----
    let colorTimer;
    document.querySelectorAll('[data-color]').forEach(input => input.addEventListener('input', () => {
        clearTimeout(colorTimer);
        colorTimer = setTimeout(() => change({ [input.dataset.color]: input.value }), 120);
    }));

    const notes = {
        sides: 'Tap the left side to go back and the right side to go on. Tap the middle to hide or show the bars.',
        onehand: 'Tap anywhere to go on, or the left edge to go back. Tap near the top to hide or show the bars.',
    };
    function reflect() {
        $('custom-colors').hidden = settings.theme !== 'custom';
        document.querySelectorAll('[data-color]').forEach(i => { if (document.activeElement !== i) i.value = settings[i.dataset.color]; });
        document.body.classList.toggle('tap-zones', settings.tapZones !== 'off');
        if (settings.tapZones === 'off') document.body.classList.remove('bars-hidden');
        $('tap-note').hidden = settings.tapZones === 'off';
        $('tap-note').textContent = notes[settings.tapZones] ?? '';
        showRuler();
    }

    // ---- tapping the page ----
    const stage = document.querySelector('.reader-stage');
    const scrolls = () => format === 'epub' && settings.flow !== 'paginated';
    let tapTimer, pointerDown = null;
    /** Called for a tap at (x, y) on the screen. It waits a moment: a second tap looks a word up instead. */
    function tapped(e, x, y, selection) {
        clearTimeout(tapTimer);
        if (settings.tapZones === 'off' || e.detail > 1 || e.button || window.folioListen?.isOpen()) return;
        if (e.target.closest?.('a[href], button, input, select, textarea, summary, audio, video')) return;
        // The press that closed a panel or a menu, or dragged over text, isn't a page turn.
        if (pointerDown?.busy || Math.hypot(x - pointerDown?.x, y - pointerDown?.y) > 12) return;
        tapTimer = setTimeout(() => {
            if (FolioReader.popupOpen() || (selection && !selection.isCollapsed)) return;
            const r = stage.getBoundingClientRect(), across = (x - r.left) / r.width, down = (y - r.top) / r.height;
            const bars = () => document.body.classList.toggle('bars-hidden');
            if (scrolls()) { bars(); return; }
            if (settings.tapZones === 'onehand') {
                if (down < 0.15) bars(); else if (across < 0.2) FolioReader.prev(); else FolioReader.next();
            } else if (across < 0.33) FolioReader.prev();
            else if (across > 0.67) FolioReader.next();
            else bars();
        }, 260);
    }
    function pressed(x, y) {
        pointerDown = { x, y, busy: FolioReader.popupOpen() || FolioReader.panelOpen() };
    }
    stage.addEventListener('pointerdown', e => {
        pressed(e.clientX, e.clientY);
        if (pointerDown.busy && settings.tapZones !== 'off' && !e.target.closest('button')) FolioReader.closePanels();
    }, true);
    stage.addEventListener('click', e => tapped(e, e.clientX, e.clientY, getSelection()));
    // Keyboard users can always get the bars back.
    document.addEventListener('keydown', e => { if (e.key === 'Tab' || e.key === 'Escape') document.body.classList.remove('bars-hidden'); });

    // ---- reading ruler ----
    const ruler = $('ruler'), grip = $('ruler-grip');
    const heights = { small: 44, medium: 84, large: 150 };
    let rulerY = null, dragging = false;
    function showRuler() {
        const h = heights[settings.ruler];
        ruler.hidden = !h;
        if (!h) return;
        ruler.style.height = `${h}px`;
        placeRuler(rulerY ?? stage.clientHeight * 0.3);
    }
    function placeRuler(center) {
        const h = ruler.offsetHeight;
        rulerY = Math.min(stage.clientHeight - h / 2, Math.max(h / 2, center));
        ruler.style.transform = `translateY(${rulerY - h / 2}px)`;
    }
    const toStage = y => y - stage.getBoundingClientRect().top;
    // A mouse carries the ruler along; on a touch screen it is dragged by its handle.
    const follow = (e, y) => { if (!ruler.hidden && !dragging && e.pointerType === 'mouse') placeRuler(toStage(y)); };
    stage.addEventListener('pointermove', e => follow(e, e.clientY));
    grip.addEventListener('pointerdown', e => { dragging = true; grip.setPointerCapture(e.pointerId); });
    grip.addEventListener('pointermove', e => { if (dragging) placeRuler(toStage(e.clientY)); });
    for (const t of ['pointerup', 'pointercancel']) grip.addEventListener(t, () => { dragging = false; });
    function rulerKeys(e) {
        if (ruler.hidden || (e.key !== 'ArrowDown' && e.key !== 'ArrowUp') || e.target.closest?.('input, textarea, select, .panel')) return;
        e.preventDefault();
        placeRuler(rulerY + (e.key === 'ArrowDown' ? 1 : -1) * ruler.offsetHeight * 0.8);
    }
    document.addEventListener('keydown', rulerKeys);
    window.addEventListener('resize', () => { if (!ruler.hidden) placeRuler(rulerY ?? 0); });

    /** An EPUB chapter lives in its own frame: pass its taps, mouse and keys on, in screen coordinates. */
    function attach(contents) {
        const doc = contents.document, frame = () => contents.window.frameElement.getBoundingClientRect();
        doc.addEventListener('pointerdown', e => { const f = frame(); pressed(e.clientX + f.left, e.clientY + f.top); if (pointerDown.busy && settings.tapZones !== 'off') FolioReader.closePanels(); }, true);
        doc.addEventListener('click', e => { const f = frame(); tapped(e, e.clientX + f.left, e.clientY + f.top, contents.window.getSelection()); });
        doc.addEventListener('pointermove', e => { if (!ruler.hidden) follow(e, e.clientY + frame().top); });
        doc.addEventListener('keydown', rulerKeys);
    }

    return { attach, fontFor };
})();
