// Voices for listen mode, shared by the reader and the book page:
// the voice list, your account's listening defaults, each book's cast, automatic character voices,
// and the "Character voices" editor.
window.FolioVoices = (() => {
    const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };
    const debounce = (fn, ms) => { let t; return (...a) => { clearTimeout(t); t = setTimeout(() => fn(...a), ms); }; };

    // ---------- the voice list ----------
    // Each option: { value: 'k:af_heart' | 'd:<voiceURI>', label, group, lang }.
    let serverLoad = null;
    function server() {
        serverLoad ??= folio.api('/api/tts').then(r => r.ok ? r.json() : null).catch(() => null)
            .then(s => s ?? { available: false, voices: [], defaultVoice: null });
        return serverLoad;
    }
    const synth = window.speechSynthesis;
    function deviceVoices() { return synth ? synth.getVoices() : []; }

    /** Every voice a reader can pick, server voices first. lang: the book's language, to sort device voices. */
    async function options(lang = 'en') {
        const s = await server();
        const out = [];
        if (s.available) for (const v of s.voices)
            out.push({ value: `k:${v.id}`, label: `${v.name} · ${v.language}${v.gender ? `, ${v.gender}` : ''}`, group: 'Folio server (Kokoro)', lang: v.language, gender: v.gender });
        const local = deviceVoices().slice().sort((a, b) =>
            (b.lang.toLowerCase().startsWith(lang) - a.lang.toLowerCase().startsWith(lang)) || a.name.localeCompare(b.name));
        for (const v of local) out.push({ value: `d:${v.voiceURI}`, label: `${v.name} · ${v.lang}${v.localService ? '' : ' (online)'}`, group: 'This device', lang: v.lang });
        return out;
    }

    /** Fills a select with the voices, grouped, after an optional first "blank" option. */
    function fillSelect(select, list, value, blankLabel = null) {
        select.replaceChildren();
        if (blankLabel != null) { const o = el('option', null, blankLabel); o.value = ''; select.append(o); }
        const groups = new Map();
        for (const v of list) {
            if (!groups.has(v.group)) { const g = document.createElement('optgroup'); g.label = v.group; groups.set(v.group, g); select.append(g); }
            const o = el('option', null, v.label); o.value = v.value; groups.get(v.group).append(o);
        }
        select.value = value && list.some(v => v.value === value) ? value : (blankLabel != null ? '' : list[0]?.value ?? '');
    }
    const labelOf = (list, v) => list.find(o => o.value === v)?.label ?? 'none';
    const shortLabel = (list, v) => labelOf(list, v).split(' · ')[0];

    // ---------- account defaults and book casts, saved on the server ----------
    // Defaults: { voice, speed, castOn, dialogue }.
    let defaultsLoad = null, defaults = null;
    function getDefaults() {
        defaultsLoad ??= folio.api('/api/me/listen').then(r => r.ok ? r.json() : {}).catch(() => ({}))
            .then(d => (defaults = d ?? {}));
        return defaultsLoad;
    }
    const putDefaults = debounce(() => folio.api('/api/me/listen', {
        method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(defaults),
    }).catch(() => { }), 400);
    async function setDefaults(patch) { await getDefaults(); Object.assign(defaults, patch); putDefaults(); return defaults; }

    // Cast: { enabled, narrator, dialogue, characters: { name: voice }, fixes: { quoteKey: name }, scan: { name: lines }, gender: { name: 'm'|'f' } }.
    // In fixes, '' means "the narrator reads it" and '?' means "unknown speaker".
    async function getCast(bookId) {
        const res = await folio.api(`/api/books/${bookId}/cast`).catch(() => null);
        const c = res?.ok ? await res.json() : {};
        const d = await getDefaults();
        // A book you've never set up starts from your defaults.
        if (c.enabled === undefined && d.castOn) c.enabled = true;
        return Object.assign({ enabled: false, narrator: null, dialogue: null, characters: {}, fixes: {}, scan: {}, gender: {} }, c);
    }
    const putters = new Map();
    function saveCast(bookId, cast, onError) {
        if (!putters.has(bookId)) putters.set(bookId, debounce((c, err) => folio.api(`/api/books/${bookId}/cast`, {
            method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(c),
        }).then(r => { if (!r.ok) err?.(); }).catch(() => err?.()), 500));
        putters.get(bookId)(cast, onError);
    }

    /** The narrator for a book: the book's own choice, then your default, then the server's, then any voice. */
    function narratorFor(cast, list, serverDefault) {
        const has = v => !!v && list.some(o => o.value === v);
        if (has(cast?.narrator)) return cast.narrator;
        if (has(defaults?.voice)) return defaults.voice;
        if (serverDefault && has(`k:${serverDefault}`)) return `k:${serverDefault}`;
        return list[0]?.value ?? null;
    }
    const dialogueFor = (cast, list) => {
        const has = v => !!v && list.some(o => o.value === v);
        return has(cast?.dialogue) ? cast.dialogue : has(defaults?.dialogue) ? defaults.dialogue : null;
    };

    // ---------- automatic character voices ----------
    // Each character without a voice you picked gets one from a hash of their name, so it stays the
    // same every visit. The busiest speakers get voices of their own (no two alike while there are
    // enough), matched to gender when the book makes it clear; people with a line or two share a few
    // background voices.
    const BACKGROUND_PER_GENDER = 2, MAIN_LINES = 3;
    function voiceGender(o) {
        if (!o) return null;
        if (o.value.startsWith('k:')) return { f: 'f', m: 'm' }[o.value[3]] ?? null;
        const name = o.label.toLowerCase();
        return /female|woman|girl|samantha|zira|victoria|karen|moira|tessa|fiona|susan|hazel|aria|jenny/.test(name) ? 'f'
            : /\bmale\b|\bman\b|daniel|david|mark|alex|fred|george|guy|ryan|james/.test(name) ? 'm' : null;
    }
    function ranked(cast) {
        const names = new Set([...Object.keys(cast.characters ?? {}), ...Object.keys(cast.scan ?? {})]);
        return [...names].sort((a, b) => ((cast.scan?.[b] ?? 0) - (cast.scan?.[a] ?? 0)) || a.localeCompare(b));
    }
    const autoCache = new WeakMap();
    function autoVoices(cast, list, narrator, lang = 'en', excludeServer = false) {
        const key = JSON.stringify([list.length, excludeServer, narrator, dialogueFor(cast, list), cast.characters, cast.scan, cast.gender]);
        const hit = autoCache.get(cast);
        if (hit?.key === key) return hit;
        const usable = list.filter(o => !(excludeServer && o.value.startsWith('k:')));
        const kokoroLang = { en: 'ab', es: 'e', fr: 'f', hi: 'h', it: 'i', ja: 'j', pt: 'p', zh: 'z' }[lang] ?? '';
        const serverVoices = usable.filter(o => o.value.startsWith('k:'));
        let pool = serverVoices.length ? serverVoices : usable;
        const fits = pool.filter(o => o.value.startsWith('k:') ? (!kokoroLang || kokoroLang.includes(o.value[2])) : o.lang?.toLowerCase().startsWith(lang));
        if (fits.length) pool = fits;
        const others = pool.filter(o => o.value !== narrator && o.value !== dialogueFor(cast, list));
        if (others.length) pool = others;
        const by = g => pool.filter(o => voiceGender(o) === g);
        const background = { m: by('m').slice(-BACKGROUND_PER_GENDER), f: by('f').slice(-BACKGROUND_PER_GENDER) };
        background.x = [...background.m, ...background.f];
        if (!background.x.length) background.x = pool.slice(-BACKGROUND_PER_GENDER);
        // With only a handful of voices, everyone shares the whole set instead.
        const reserved = new Set(pool.length >= 8 ? background.x : []);
        const main = pool.filter(o => !reserved.has(o));
        const mainBy = g => main.filter(o => voiceGender(o) === g);
        const used = new Set(Object.values(cast.characters ?? {}).filter(Boolean));
        const map = new Map();
        for (const name of ranked(cast)) {
            if (cast.characters?.[name]) continue;
            const g = cast.gender?.[name] ?? null;
            if ((cast.scan?.[name] ?? 0) >= MAIN_LINES) {
                let l = g ? mainBy(g) : main;
                if (!l.length) l = main.length ? main : pool;
                if (!l.length) continue;
                const start = FolioSpeakers.hash(name) % l.length;
                let pick = l[start];
                for (let i = 0; i < l.length; i++) { const o = l[(start + i) % l.length]; if (!used.has(o.value)) { pick = o; break; } }
                used.add(pick.value);
                map.set(name, pick.value);
            } else {
                const l = g && background[g].length ? background[g] : background.x;
                if (l.length) map.set(name, l[FolioSpeakers.hash(name) % l.length].value);
            }
        }
        const result = {
            key, map,
            voiceFor(name) {
                if (map.has(name)) return map.get(name);
                const g = FolioSpeakers.gender(name, null);
                const l = g && background[g].length ? background[g] : background.x;
                return l.length ? l[FolioSpeakers.hash(name) % l.length].value : null;
            },
        };
        autoCache.set(cast, result);
        return result;
    }

    /** Scans a book's characters and stores them on the cast. scan(onProgress) returns Map name -> tally. */
    async function scanInto(cast, scan, onProgress, max = 500) {
        const tally = await scan(onProgress);
        const found = [...tally].filter(([, t]) => t.tagged >= 1).sort((a, b) => b[1].lines - a[1].lines).slice(0, max);
        cast.scan = Object.fromEntries(found.map(([name, t]) => [name, t.lines]));
        for (const name of Object.keys(cast.characters ?? {})) cast.scan[name] ??= tally.get(name)?.lines ?? 0;
        cast.gender = Object.fromEntries(found.map(([name, t]) => [name, FolioSpeakers.gender(name, t)]).filter(([, g]) => g));
        cast.scanned = new Date().toISOString();
        return found.length;
    }

    // ---------- hearing a voice ----------
    let samplePlayer = null;
    /** Plays a short sample of a voice. Resolves when it has started (or failed). */
    async function sample(voice, text, rate = 1) {
        stopSample();
        if (!voice) return false;
        if (voice.startsWith('k:')) {
            const res = await folio.api('/api/tts/speech', {
                method: 'POST', headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ text, voice: voice.slice(2) }),
            }).catch(() => null);
            if (!res?.ok) return false;
            samplePlayer = new Audio(URL.createObjectURL(await res.blob()));
            samplePlayer.playbackRate = rate;
            if ('preservesPitch' in samplePlayer) samplePlayer.preservesPitch = true;
            await samplePlayer.play().catch(() => { });
            return true;
        }
        if (!synth) return false;
        const u = new SpeechSynthesisUtterance(text);
        const v = deviceVoices().find(x => x.voiceURI === voice.slice(2));
        if (v) { u.voice = v; u.lang = v.lang; }
        u.rate = Math.min(rate, 3);
        synth.cancel();
        synth.speak(u);
        return true;
    }
    function stopSample() { samplePlayer?.pause(); samplePlayer = null; }

    /** A small ▶ button that plays a sample of whatever voice() returns. */
    function sampleButton(voice, text, label = 'Hear this voice') {
        const b = el('button', 'cast-sample', '▶');
        b.type = 'button'; b.title = label; b.setAttribute('aria-label', label);
        b.addEventListener('click', async e => {
            e.preventDefault(); e.stopPropagation();
            b.disabled = true; b.classList.add('busy');
            const ok = await sample(voice(), text());
            b.disabled = false; b.classList.remove('busy');
            if (!ok) b.title = "Couldn't play a sample";
        });
        return b;
    }

    // ---------- the editor ----------
    /**
     * Draws the character voices editor into container.
     * ctx: { cast, list (voice options), serverDefault, lang, save(), changed(what), scan?: (onProgress) => Promise<Map>, toast(text) }
     */
    function editor(container, ctx) {
        let showAll = false, filter = '', scanning = false;
        const TOP = 10;
        const { cast } = ctx;
        const draw = () => {
            container.replaceChildren();
            const list = ctx.list;
            const row = (label, control, hear) => {
                const r = el('div', 'cast-row');
                const name = el('label', 'cast-name', label);
                if (control.id) name.htmlFor = control.id;
                const pick = el('div', 'cast-pick');
                pick.append(control);
                if (hear) pick.append(hear);
                r.append(name, pick);
                return r;
            };
            const effective = (select, fallback) => () => select.value || fallback();

            // Narrator: this book, and your default for every book.
            const narr = el('select'); narr.id = 'cast-narrator';
            const myDefault = defaults?.voice && list.some(o => o.value === defaults.voice) ? defaults.voice : null;
            const fallback = narratorFor({ narrator: null }, list, ctx.serverDefault);
            fillSelect(narr, list, cast.narrator, `My default (${shortLabel(list, myDefault ?? fallback)})`);
            narr.addEventListener('change', () => { cast.narrator = narr.value || null; ctx.save(); ctx.changed?.('narrator'); draw(); });
            container.append(row('Narrator for this book', narr,
                sampleButton(effective(narr, () => myDefault ?? fallback), () => 'It was a quiet morning, and the river ran past the old stone mill.')));

            const def = el('select'); def.id = 'cast-default-narrator';
            fillSelect(def, list, myDefault, ctx.serverDefault ? `Server default (${shortLabel(list, `k:${ctx.serverDefault}`)})` : 'First available voice');
            def.addEventListener('change', async () => { await setDefaults({ voice: def.value || null }); ctx.changed?.('default'); draw(); });
            container.append(row('My default narrator (all books)', def,
                sampleButton(effective(def, () => fallback), () => 'It was a quiet morning, and the river ran past the old stone mill.')));

            const toggle = el('label', 'cast-toggle');
            const box = el('input'); box.type = 'checkbox'; box.checked = !!cast.enabled; box.id = 'cast-enabled';
            toggle.append(box, el('span', null, 'Give characters their own voices'));
            box.addEventListener('change', () => {
                cast.enabled = box.checked;
                if (cast.enabled && !Object.keys(cast.scan ?? {}).length && ctx.scan && !scanning) scan();
                ctx.save(); ctx.changed?.('enabled'); draw();
            });
            container.append(toggle);

            const dlg = el('select'); dlg.id = 'cast-dialogue';
            const defDialogue = defaults?.dialogue && list.some(o => o.value === defaults.dialogue) ? defaults.dialogue : null;
            fillSelect(dlg, list, cast.dialogue, defDialogue ? `My default (${shortLabel(list, defDialogue)})` : 'Same as narrator');
            dlg.addEventListener('change', () => { cast.dialogue = dlg.value || null; ctx.save(); ctx.changed?.('dialogue'); draw(); });
            container.append(row('Unknown speakers', dlg,
                sampleButton(effective(dlg, () => defDialogue ?? narratorFor(cast, list, ctx.serverDefault)), () => '“Who goes there?” someone called from the dark.')));

            const names = ranked(cast);
            container.append(el('div', 'panel-head cast-head', names.length ? `Characters (${names.length})` : 'Characters'));
            if (scanning) container.append(el('p', 'cast-note cast-progress', 'Reading the book for speakers…'));
            if (!names.length && !scanning) container.append(el('p', 'cast-note', ctx.scan
                ? 'No characters yet. Find them in the book, or tap the speaker name while listening to add one.'
                : 'No characters yet. Open the book in the reader to find them.'));
            if (names.length > TOP) {
                const search = el('input', 'cast-search'); search.type = 'search'; search.placeholder = 'Find a character…'; search.value = filter;
                search.setAttribute('aria-label', 'Find a character');
                search.addEventListener('input', () => { filter = search.value; drawList(); });
                container.append(search);
            }
            const listEl = el('div', 'cast-list');
            container.append(listEl);
            const more = el('button', 'cast-btn cast-more'); more.type = 'button';
            more.addEventListener('click', () => { showAll = !showAll; drawList(); });
            container.append(more);

            function drawList() {
                listEl.replaceChildren();
                const q = filter.trim().toLowerCase();
                const matching = q ? names.filter(n => n.toLowerCase().includes(q)) : names;
                const shown = q || showAll ? matching : matching.slice(0, TOP);
                const auto = autoVoices(cast, list, narratorFor(cast, list, ctx.serverDefault), ctx.lang);
                for (const name of shown) {
                    const sel = el('select'); sel.dataset.character = name;
                    fillSelect(sel, list, cast.characters?.[name], `Automatic (${shortLabel(list, auto.voiceFor(name))})`);
                    sel.addEventListener('change', () => {
                        cast.characters ??= {};
                        if (sel.value) cast.characters[name] = sel.value; else delete cast.characters[name];
                        ctx.save(); ctx.changed?.('character', name); drawList();
                    });
                    sel.id = `cast-char-${FolioSpeakers.hash(name).toString(36)}`;
                    const r = row(name, sel, sampleButton(effective(sel, () => auto.voiceFor(name)), () => `“Hello. My name is ${name}.”`, `Hear ${name}`));
                    const lines = cast.scan?.[name], g = cast.gender?.[name];
                    const info = [lines ? `${lines} line${lines === 1 ? '' : 's'}` : null, g === 'm' ? 'he' : g === 'f' ? 'she' : null].filter(Boolean).join(' · ');
                    if (info) r.querySelector('.cast-name').append(el('small', 'muted', info));
                    listEl.append(r);
                }
                if (q && !matching.length) listEl.append(el('p', 'cast-note', 'Nobody by that name.'));
                more.hidden = !!q || names.length <= TOP;
                more.textContent = showAll ? 'Show fewer' : `Show all ${names.length}`;
            }
            drawList();

            const actions = el('div', 'cast-actions');
            if (ctx.scan) {
                const b = el('button', 'cast-btn', Object.keys(cast.scan ?? {}).length ? 'Find characters again' : 'Find characters');
                b.type = 'button'; b.id = 'cast-scan'; b.disabled = scanning;
                b.addEventListener('click', scan);
                actions.append(b);
            }
            if (Object.keys(cast.characters ?? {}).length) {
                const b = el('button', 'cast-btn', 'Use automatic voices for everyone');
                b.type = 'button'; b.id = 'cast-reset';
                b.addEventListener('click', () => { cast.characters = {}; ctx.save(); ctx.changed?.('reset'); draw(); });
                actions.append(b);
            }
            const keep = el('button', 'cast-btn', 'Use these as my defaults');
            keep.type = 'button'; keep.id = 'cast-make-default';
            keep.title = 'New books start with this narrator, this unknown-speaker voice, and character voices on or off as here';
            keep.addEventListener('click', async () => {
                await setDefaults({ voice: narratorFor(cast, list, ctx.serverDefault), dialogue: cast.dialogue ?? defaults?.dialogue ?? null, castOn: !!cast.enabled });
                ctx.toast?.('Saved as your defaults for every book.');
                draw();
            });
            actions.append(keep);
            container.append(actions);
            container.append(el('p', 'cast-note', 'Busy characters get their own voice automatically; people with a line or two share a few background voices. Pick a voice to override. If a line has the wrong speaker, tap the name above the text while listening; Folio remembers. Saved to your account.'));
        };
        async function scan() {
            if (scanning || !ctx.scan) return;
            scanning = true;
            draw();
            try {
                const n = await scanInto(cast, ctx.scan, f => {
                    const p = container.querySelector('.cast-progress');
                    if (p) p.textContent = `Reading the book for speakers… ${Math.round(f * 100)}%`;
                });
                ctx.save();
                ctx.toast?.(n ? `Found ${n} character${n === 1 ? '' : 's'}.` : 'No named speakers found.');
                ctx.changed?.('scan');
            } catch (e) {
                console.warn(e);
                ctx.toast?.("Couldn't read the whole book for speakers.");
            } finally { scanning = false; draw(); }
        }
        draw();
        return { redraw: draw, scan };
    }

    return {
        sample, stopSample,
        server, options, deviceVoices, fillSelect, labelOf,
        getDefaults, setDefaults, defaults: () => defaults ?? {},
        getCast, saveCast, narratorFor, dialogueFor,
        autoVoices, ranked, scanInto, editor,
    };
})();
