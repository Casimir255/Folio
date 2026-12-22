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
        // Character voices are on for a new book unless you turned them off in your defaults.
        if (c.enabled === undefined) c.enabled = d.castOn !== false;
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
    // ---------- the server's AI notes on a book (speakers, moods, character voices, pronunciations) ----------
    // Attached to the cast as cast._ai (not saved with it): { lines: { quoteKey: [speaker, tone] }, characters, pronounce, complete }.
    let serverMoods = true;   // false when an admin switched moods off for everyone
    async function getAi(bookId) {
        const res = await folio.api(`/api/books/${bookId}/listen-ai`).catch(() => null);
        const state = res?.ok ? await res.json() : null;
        if (state) serverMoods = state.ai?.moods !== false;
        return state;
    }
    // The server's rules for who says each line ({ quoteKey: [speaker, tone] }); null when offline.
    // With fixes (your corrections, { quoteKey: name }), the server takes those as facts instead of the saved ones
    // and places the lines around them again: used right after you correct a line.
    async function getRules(bookId, fixes) {
        const res = await folio.api(`/api/books/${bookId}/speakers`, fixes ? {
            method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ fixes }),
        } : undefined).catch(() => null);
        return res?.ok ? await res.json() : null;
    }
    // found: { lines: { quoteKey: [speaker, tone] }, people: [{ name, lines, gender }] } from the server.
    function attachRules(cast, found) {
        const lines = found?.lines ?? null;
        Object.defineProperty(cast, '_rules', { value: lines ?? null, enumerable: false, configurable: true, writable: true });
        // For words different people say ("Yes."): looked up with the quote before them, as "key~previous key".
        Object.defineProperty(cast, '_rulesContext', { value: found?.context ?? null, enumerable: false, configurable: true, writable: true });
        const counts = {}, genders = {};
        for (const p of found?.people ?? []) { counts[p.name] = p.lines; if (p.gender) genders[p.name] = p.gender; }
        Object.defineProperty(cast, '_ruleCounts', { value: found?.people ? counts : null, enumerable: false, configurable: true, writable: true });
        Object.defineProperty(cast, '_ruleGender', { value: genders, enumerable: false, configurable: true, writable: true });
        return cast;
    }
    function attachAi(cast, state) {
        Object.defineProperty(cast, '_ai', { value: state?.result ?? null, enumerable: false, configurable: true, writable: true });
        Object.defineProperty(cast, '_aiState', { value: state ?? null, enumerable: false, configurable: true, writable: true });
        return cast;
    }
    const aiTraits = (cast, name) => cast._ai?.characters?.find(c => c.name === name) ?? null;
    const aiLines = (cast, name) => cast._ruleCounts?.[name] ?? cast.scan?.[name] ?? aiTraits(cast, name)?.lines ?? 0;

    // How some Kokoro voices sound, roughly, so a "gruff old sailor" gets a deeper, older voice.
    // Only a hint: voices not listed still get picked, by name.
    const KOKORO_TRAITS = {
        am_onyx: 'deep', am_fenrir: 'deep gravelly harsh', bm_george: 'old deep warm', bm_lewis: 'deep husky', am_santa: 'old warm gentle',
        bm_daniel: 'crisp adult', am_michael: 'warm adult', am_adam: 'adult', am_eric: 'crisp adult', am_echo: 'soft gentle',
        am_puck: 'young bright', am_liam: 'young bright', bm_fable: 'young bright',
        af_heart: 'warm gentle', af_bella: 'bright', af_nicole: 'soft husky whisper', af_sky: 'young bright', af_sarah: 'warm',
        af_river: 'soft gentle', af_kore: 'crisp', af_aoede: 'soft', af_jessica: 'bright young', af_nova: 'bright', af_alloy: 'crisp',
        bf_emma: 'warm adult', bf_isabella: 'crisp', bf_alice: 'crisp adult', bf_lily: 'young soft',
    };
    function traitScore(o, t) {
        if (!t || !o.value.startsWith('k:')) return 0;
        const words = KOKORO_TRAITS[o.value.slice(2)] ?? '';
        let score = 0;
        if (t.age && words.includes(t.age)) score += 2;
        if (t.age === 'child' && words.includes('young')) score += 2;
        for (const w of (t.voice ?? '').split(/[\s,]+/)) if (w && words.includes(w)) score += 1;
        return score;
    }

    function voiceGender(o) {
        if (!o) return null;
        if (o.value.startsWith('k:')) return { f: 'f', m: 'm' }[o.value[3]] ?? null;
        const name = o.label.toLowerCase();
        return /female|woman|girl|samantha|zira|victoria|karen|moira|tessa|fiona|susan|hazel|aria|jenny/.test(name) ? 'f'
            : /\bmale\b|\bman\b|daniel|david|mark|alex|fred|george|guy|ryan|james/.test(name) ? 'm' : null;
    }
    function ranked(cast) {
        // The server's list when we have it: people who actually speak, busiest first, plus anyone you gave a voice.
        if (cast._ruleCounts) {
            const names = new Set([...Object.keys(cast._ruleCounts), ...Object.keys(cast.characters ?? {})]);
            return [...names].sort((a, b) => (aiLines(cast, b) - aiLines(cast, a)) || a.localeCompare(b));
        }
        const names = new Set([...Object.keys(cast.characters ?? {}), ...Object.keys(cast.scan ?? {}), ...(cast._ai?.characters ?? []).map(c => c.name),
            ...Object.entries(cast._ruleCounts ?? {}).filter(([, n]) => n >= 2).map(([name]) => name)]);
        return [...names].sort((a, b) => (aiLines(cast, b) - aiLines(cast, a)) || a.localeCompare(b));
    }
    const autoCache = new WeakMap();
    function autoVoices(cast, list, narrator, lang = 'en', excludeServer = false) {
        const key = JSON.stringify([list.length, excludeServer, narrator, dialogueFor(cast, list), cast.characters, cast.scan, cast.gender, cast._ai?.characters, cast._ruleCounts]);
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
            const traits = aiTraits(cast, name);
            const g = (cast.gender?.[name] ?? cast._ruleGender?.[name]) ?? ({ male: 'm', female: 'f' }[traits?.gender] ?? null);
            if (aiLines(cast, name) >= MAIN_LINES) {
                let l = g ? mainBy(g) : main;
                if (!l.length) l = main.length ? main : pool;
                if (!l.length) continue;
                const start = FolioSpeakers.hash(name) % l.length;
                // In name order from a fixed start; the AI's description of the character can move a better fit to the front.
                const order = l.map((_, i) => l[(start + i) % l.length]);
                if (traits) order.sort((a, b) => traitScore(b, traits) - traitScore(a, traits));
                let pick = order[0];
                for (const o of order) if (!used.has(o.value)) { pick = o; break; }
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

    // ---------- styled text (italics and bold) ----------
    // Saved with your account defaults as styled: { on, italic: {...}, bold: {...} }. Each style:
    // voice ('' = the speaker's own voice), mix (how much of that voice to blend in, 0.1 to 1),
    // speed (-0.3 to +0.3, on top of your speed), volume (0.3 to 1.5) and effect.
    const STYLE_DEFAULTS = {
        italic: { voice: '', mix: 0.35, speed: -0.05, volume: 0.9, effect: 'room' },
        bold: { voice: '', mix: 0.35, speed: -0.05, volume: 1.15, effect: 'none' },
    };
    const EFFECTS = [
        ['none', 'No effect'], ['room', 'Small room (thoughts, memories)'], ['distant', 'Far away'],
        ['soft', 'Soft and close (whispers)'], ['radio', 'Phone or radio (letters, messages)'],
    ];
    function styled() {
        const s = defaults?.styled ?? {};
        return {
            on: !!s.on,
            italic: { ...STYLE_DEFAULTS.italic, ...(s.italic ?? {}) },
            bold: { ...STYLE_DEFAULTS.bold, ...(s.bold ?? {}) },
        };
    }
    /** The style settings for a passage, or null when it's plain text or styled text is off. */
    function styleFor(item) {
        if (!item?.style) return null;
        const s = styled();
        return s.on ? s[item.style] ?? null : null;
    }
    // A Kokoro voice as parts: 'k:af_bella(17)+am_adam(3)@b' → { parts: [['af_bella', 17], ['am_adam', 3]], accent: 'b' }.
    function parseKokoro(v) {
        const [blend, accent = null] = v.slice(2).split('@');
        const parts = blend.split('+').map(p => { const m = /^(.+?)(?:\(([\d.]+)\))?$/.exec(p); return [m[1], Number(m[2] ?? 1)]; });
        return { parts, accent };
    }
    // Weights out of 20 (Kokoro adds them up itself), at most 4 voices, the biggest first.
    function formatKokoro(parts, accent) {
        const total = parts.reduce((n, [, w]) => n + w, 0) || 1;
        const merged = new Map();
        for (const [id, w] of parts) merged.set(id, (merged.get(id) ?? 0) + w / total);
        const list = [...merged].sort((a, b) => b[1] - a[1]).slice(0, 4).map(([id, w]) => [id, Math.round(w * 20)]).filter(([, w]) => w > 0);
        const body = list.length === 1 ? list[0][0] : list.map(([id, w]) => `${id}(${w})`).join('+');
        return `k:${body}${accent ? '@' + accent : ''}`;
    }
    /** A Kokoro voice blend, e.g. 'k:af_heart(7)+af_bella(3)'. Device voices can't blend, so the stronger one wins. */
    function mixVoice(base, style, usable = () => true) {
        const other = style?.voice;
        if (!other || other === base || !usable(other)) return base;
        const mix = Math.min(1, Math.max(0.1, Number(style.mix) || 0.35));
        if (mix >= 0.95) return other;
        if (base?.startsWith('k:') && other.startsWith('k:')) {
            const a = parseKokoro(base), b = parseKokoro(other);
            const scale = (parts, f) => { const t = parts.reduce((n, [, w]) => n + w, 0) || 1; return parts.map(([id, w]) => [id, w / t * f]); };
            return formatKokoro([...scale(a.parts, 1 - mix), ...scale(b.parts, mix)], a.accent);
        }
        return mix >= 0.5 ? other : base;
    }

    // ---------- one narrator, a light touch per character ----------
    // Modes: 'narrator' (default: everyone is read by the narrator, each character a steady variation of it),
    // 'cast' (a different voice per character) and 'off' (the narrator reads everything the same).
    // With character voices off, the narrator reads the whole book as is: no blends, pitch or accents.
    const MODES = [['narrator', 'One narrator, a light touch per character'], ['cast', 'A different voice per character']];
    function modeOf(cast) {
        if (!cast?.enabled) return 'off';
        const m = cast?.mode ?? defaults?.voiceMode ?? 'narrator';
        return MODES.some(([v]) => v === m) ? m : 'narrator';
    }
    // How different characters sound from the narrator: 0 (not at all) to 1. Saved with your defaults.
    const variation = () => { const v = Number(defaults?.variation); return Number.isFinite(v) ? Math.min(1, Math.max(0, v)) : 0.4; };
    const accentsOn = () => defaults?.accents !== false;
    // Only give a line a character's voice when Folio is sure who says it; otherwise the narrator reads it. Default on.
    const sureOnly = () => defaults?.sureOnly !== false;
    const ACCENT_NAMES = { a: 'American', b: 'British' };
    /**
     * A character's version of the narrator, the same every time: a little of another voice blended in
     * (up to 30%, matched to the character's gender when known), a slightly higher or lower voice, and for
     * English, maybe the other accent (American or British). { voice, pitch (-0.05 to 0.05), label }.
     */
    function narratorVariant(name, narrator, list, cast) {
        const s = variation();
        if (!name || !narrator || s <= 0) return { voice: narrator, pitch: 0, label: 'Narrator' };
        const h = FolioSpeakers.hash(name);
        const traits = aiTraits(cast, name);
        const g = cast?.gender?.[name] ?? cast?._ruleGender?.[name] ?? ({ male: 'm', female: 'f' }[traits?.gender] ?? FolioSpeakers.gender(name, null));
        // Pitch: men a touch lower, women a touch higher, everyone else either way.
        const size = 0.015 + ((h >>> 8) % 5) / 4 * 0.035;
        const pitch = (g === 'm' ? -1 : g === 'f' ? 1 : ((h >>> 12) & 1 ? 1 : -1)) * size * s;
        if (!narrator.startsWith('k:')) return { voice: narrator, pitch, label: pitch > 0 ? 'Narrator, a little higher' : 'Narrator, a little lower' };

        const base = parseKokoro(narrator);
        const lang = base.parts[0][0][0];
        const mine = new Set(base.parts.map(([id]) => id));
        let pool = list.filter(o => o.value.startsWith('k:') && !o.value.includes('+') && !mine.has(o.value.slice(2)));
        const sameLang = pool.filter(o => o.value[2] === lang || ('ab'.includes(lang) && 'ab'.includes(o.value[2])));
        if (sameLang.length) pool = sameLang;
        const byGender = g ? pool.filter(o => voiceGender(o) === g) : [];
        if (byGender.length) pool = byGender;
        const touch = pool.length ? pool[h % pool.length] : null;
        const weight = Math.round(s * 6) / 20;   // 0 to 30%
        let accent = base.accent;
        if (accentsOn() && 'ab'.includes(lang) && ((h >>> 4) % 3 === 0)) accent = (accent ?? lang) === 'a' ? 'b' : 'a';
        if (accent === lang) accent = null;
        const voice = touch && weight > 0 ? mixVoice(narrator, { voice: touch.value, mix: weight }) : narrator;
        const withAccent = accent ? `${voice.replace(/@[a-z]$/, '')}@${accent}` : voice.replace(/@[a-z]$/, '');
        const bits = [];
        if (touch && weight > 0) bits.push(`${Math.round(weight * 100)}% ${shortLabel(list, touch.value)}`);
        if (accent) bits.push(`${ACCENT_NAMES[accent]} accent`);
        bits.push(pitch > 0 ? 'a little higher' : 'a little lower');
        return { voice: withAccent, pitch, label: 'Narrator + ' + bits.join(', ') };
    }
    // Moods the AI heard in a line. Kokoro has no emotion control, so it's speed, volume and a touch of effect.
    const MOODS = {
        angry: { speed: 0.06, volume: 1.15, effect: 'none' }, shouting: { speed: 0.04, volume: 1.3, effect: 'none' },
        whisper: { speed: -0.06, volume: 0.7, effect: 'soft' }, excited: { speed: 0.08, volume: 1.1, effect: 'none' },
        sad: { speed: -0.08, volume: 0.85, effect: 'none' }, fearful: { speed: 0.05, volume: 0.9, effect: 'none' },
        laughing: { speed: 0.03, volume: 1.05, effect: 'none' },
    };
    const moodsOn = () => serverMoods && defaults?.moods !== false;
    function moodFor(tone) { return moodsOn() && MOODS[tone] ? { voice: '', mix: 0, ...MOODS[tone] } : null; }
    const clampRate = r => Math.min(3.5, Math.max(0.4, r));
    function rateFor(speed, style) { return clampRate(speed * (1 + (style ? Number(style.speed) || 0 : 0))); }

    // Per-book pronunciations: cast.pronounce = [{ word, say }]. say is a respelling ("Hermy-own-ee")
    // or IPA between slashes ("/hɜːˈmaɪəni/"), which only server voices understand.
    const escapeRe = t => t.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
    function pronounce(text, list, serverVoice) {
        if (!list?.length || !text) return text;
        for (const p of list) {
            const word = (p.word ?? '').trim(), say = (p.say ?? '').trim();
            if (!word || !say) continue;
            const ipa = /^\/.+\/$/.test(say);
            if (ipa && !serverVoice) continue;
            const re = new RegExp(`(?<![\\p{L}\\p{N}])${escapeRe(word)}(?![\\p{L}\\p{N}])`, 'giu');
            // Kokoro reads [word](/IPA/) as those sounds (misaki markup). Brackets in the text would confuse it.
            text = text.replace(re, m => ipa ? `[${m.replace(/[\[\]()]/g, '')}](${say.replace(/[()[\]]/g, '')})` : say);
        }
        return text;
    }

    // Effects through Web Audio, set up the first time an audio element needs one.
    const graphs = new WeakMap();
    let audioCtx = null;
    function impulse(ctx, seconds, decay) {
        const n = Math.floor(ctx.sampleRate * seconds), buf = ctx.createBuffer(2, n, ctx.sampleRate);
        for (let ch = 0; ch < 2; ch++) {
            const d = buf.getChannelData(ch);
            for (let i = 0; i < n; i++) d[i] = (Math.random() * 2 - 1) * Math.pow(1 - i / n, decay);
        }
        return buf;
    }
    /** Applies an effect and volume to an audio element (volume above 1 and effects need Web Audio). */
    // Your volume for listening (0 to 1, saved with your defaults); styles and moods are relative to it.
    const masterVolume = () => { const v = Number(defaults?.volume); return Number.isFinite(v) ? Math.min(1, Math.max(0, v)) : 1; };
    function applyEffect(audioEl, effect = 'none', volume = 1) {
        volume *= masterVolume();
        let g = graphs.get(audioEl);
        if (!g && effect === 'none' && volume <= 1) { audioEl.volume = Math.max(0, volume); return; }
        if (!g) {
            try {
                audioCtx ??= new (window.AudioContext || window.webkitAudioContext)();
                const ctx = audioCtx;
                const src = ctx.createMediaElementSource(audioEl);
                const hp = ctx.createBiquadFilter(); hp.type = 'highpass';
                const lp = ctx.createBiquadFilter(); lp.type = 'lowpass';
                const gain = ctx.createGain(), wet = ctx.createGain();
                const verb = ctx.createConvolver(); verb.buffer = impulse(ctx, 1.4, 3);
                src.connect(hp); hp.connect(lp); lp.connect(gain); gain.connect(ctx.destination);
                gain.connect(verb); verb.connect(wet); wet.connect(ctx.destination);
                g = { ctx, hp, lp, gain, wet };
                graphs.set(audioEl, g);
                audioEl.volume = 1;
            } catch (e) { console.warn('No audio effects here', e); audioEl.volume = Math.min(1, volume); return; }
        }
        g.ctx.resume?.().catch(() => { });
        const set = (param, v) => param.setTargetAtTime(v, g.ctx.currentTime, 0.02);
        const fx = { none: [20, 20000, 0, 1], room: [20, 20000, 0.28, 1], distant: [120, 1900, 0.55, 0.8], soft: [20, 3200, 0.08, 0.85], radio: [450, 3000, 0, 1.25] }[effect] ?? [20, 20000, 0, 1];
        set(g.hp.frequency, fx[0]); set(g.lp.frequency, fx[1]); set(g.wet.gain, fx[2]); set(g.gain.gain, fx[3] * volume);
    }

    // ---------- hearing a voice ----------
    let samplePlayer = null;
    /** Plays a short sample of a voice. Resolves when it has started (or failed). */
    // opts: { rate, style (styled-text settings), pronounce (a book's list) }.
    async function sample(voice, text, opts = {}) {
        stopSample();
        if (!voice) return false;
        const style = opts.style ?? null;
        voice = mixVoice(voice, style);
        const rate = rateFor(opts.rate ?? defaults?.speed ?? 1, style);
        text = pronounce(text, opts.pronounce, voice.startsWith('k:'));
        if (voice.startsWith('k:')) {
            const res = await folio.api('/api/tts/speech', {
                method: 'POST', headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ text, voice: voice.slice(2) }),
            }).catch(() => null);
            if (!res?.ok) return false;
            samplePlayer = new Audio(URL.createObjectURL(await res.blob()));
            samplePlayer.playbackRate = rate * (1 + (opts.pitch ?? 0));
            if ('preservesPitch' in samplePlayer) samplePlayer.preservesPitch = !opts.pitch;
            applyEffect(samplePlayer, style?.effect ?? 'none', style?.volume ?? 1);
            await samplePlayer.play().catch(() => { });
            return true;
        }
        if (!synth) return false;
        const u = new SpeechSynthesisUtterance(text);
        u.volume = Math.min(1, (style?.volume ?? 1) * masterVolume());
        const v = deviceVoices().find(x => x.voiceURI === voice.slice(2));
        if (v) { u.voice = v; u.lang = v.lang; }
        u.rate = Math.min(rate, 3);
        if (opts.pitch) u.pitch = 1 + opts.pitch * 4;
        synth.cancel();
        synth.speak(u);
        return true;
    }
    function stopSample() { samplePlayer?.pause(); samplePlayer = null; }

    /** A small ▶ button that plays a sample of whatever voice() returns. */
    function sampleButton(voice, text, label = 'Hear this voice', opts = () => ({})) {
        const b = el('button', 'cast-sample', '▶');
        b.type = 'button'; b.title = label; b.setAttribute('aria-label', label);
        b.addEventListener('click', async e => {
            e.preventDefault(); e.stopPropagation();
            b.disabled = true; b.classList.add('busy');
            const ok = await sample(voice(), text(), opts());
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
        let showAll = false, filter = '', scanning = false, row;
        const openSections = new Set();
        const TOP = 10;
        const { cast } = ctx;
        const draw = () => {
            container.replaceChildren();
            const list = ctx.list;
            row = (label, control, hear) => {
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
            const narrVoice = () => narratorFor(cast, list, ctx.serverDefault);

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

            // Character voices on or off for this book, and your default for books you haven't set up.
            const toggle = el('label', 'cast-toggle');
            const box = el('input'); box.type = 'checkbox'; box.checked = !!cast.enabled; box.id = 'cast-enabled';
            toggle.append(box, el('span', null, 'Character voices in this book'));
            box.addEventListener('change', () => {
                cast.enabled = box.checked;
                if (cast.enabled && cast._rules === undefined && ctx.bookId) getRules(ctx.bookId).then(r => { attachRules(cast, r); draw(); });
                ctx.save(); ctx.changed?.('enabled'); draw();
            });
            container.append(toggle);
            const defToggle = el('label', 'cast-toggle');
            const defBox = el('input'); defBox.type = 'checkbox'; defBox.checked = defaults?.castOn !== false; defBox.id = 'cast-default-enabled';
            defToggle.append(defBox, el('span', null, 'Character voices on for books I haven’t set up'));
            defBox.addEventListener('change', async () => { await setDefaults({ castOn: defBox.checked }); ctx.changed?.('default'); });
            container.append(defToggle);
            const current = modeOf(cast);
            if (current === 'off') {
                container.append(el('p', 'cast-note', 'The narrator reads the whole book in one voice.'));
            }
            if (current !== 'off') {
            const mode = el('select'); mode.id = 'cast-mode';
            for (const [v, label] of MODES) { const o = el('option', null, label); o.value = v; mode.append(o); }
            mode.value = current;
            mode.addEventListener('change', () => {
                cast.mode = mode.value;
                if (mode.value === 'cast' && !Object.keys(cast.scan ?? {}).length && !cast._ruleCounts && ctx.scan && !scanning) scan();
                ctx.save(); ctx.changed?.('enabled'); draw();
            });
            container.append(row('Characters sound', mode));
            if (current === 'narrator') {
                // Account-wide: how far a character's voice moves from the narrator, and whether accents vary.
                const slider = el('input'); slider.type = 'range'; slider.min = '0'; slider.max = '100'; slider.step = '5'; slider.id = 'cast-variation';
                slider.value = String(Math.round(variation() * 100));
                const out = el('span', 'cast-note', variation() === 0 ? 'Off' : `${slider.value}%`);
                slider.setAttribute('aria-label', 'Character variation');
                slider.addEventListener('input', () => { out.textContent = slider.value === '0' ? 'Off' : `${slider.value}%`; });
                slider.addEventListener('change', async () => { await setDefaults({ variation: Number(slider.value) / 100 }); ctx.changed?.('variation'); draw(); });
                const box = el('div', 'cast-pick'); box.append(slider, out);
                container.append(row('Character variation', box));
                const acc = el('label', 'cast-toggle');
                const cb = el('input'); cb.type = 'checkbox'; cb.checked = accentsOn(); cb.id = 'cast-accents';
                acc.append(cb, el('span', null, 'Some characters get the other English accent (American or British)'));
                cb.addEventListener('change', async () => { await setDefaults({ accents: cb.checked }); ctx.changed?.('variation'); draw(); });
                container.append(acc);
            }
            }
            // Unknown speakers and the character list only matter with character voices on.
            const sec = el('div', 'cast-section'); sec.hidden = current === 'off'; container.append(sec);

            const sureBox = el('label', 'cast-toggle');
            const sureCb = el('input'); sureCb.type = 'checkbox'; sureCb.checked = sureOnly(); sureCb.id = 'cast-sure';
            sureBox.append(sureCb, el('span', null, 'Only when Folio is sure who’s talking (otherwise the narrator reads the line)'));
            sureCb.addEventListener('change', async () => { await setDefaults({ sureOnly: sureCb.checked }); ctx.changed?.('sure'); draw(); });
            sec.append(sureBox);

            const dlg = el('select'); dlg.id = 'cast-dialogue';
            const defDialogue = defaults?.dialogue && list.some(o => o.value === defaults.dialogue) ? defaults.dialogue : null;
            fillSelect(dlg, list, cast.dialogue, defDialogue ? `My default (${shortLabel(list, defDialogue)})` : 'Same as narrator');
            dlg.addEventListener('change', () => { cast.dialogue = dlg.value || null; ctx.save(); ctx.changed?.('dialogue'); draw(); });
            if (!sureOnly()) sec.append(row('Unknown speakers', dlg,
                sampleButton(effective(dlg, () => defDialogue ?? narratorFor(cast, list, ctx.serverDefault)), () => '“Who goes there?” someone called from the dark.')));

            const names = ranked(cast);
            sec.append(el('div', 'panel-head cast-head', names.length ? `Characters (${names.length})` : 'Characters'));
            if (scanning) sec.append(el('p', 'cast-note cast-progress', 'Reading the book for speakers…'));
            if (!names.length && !scanning) sec.append(el('p', 'cast-note', ctx.scan
                ? 'No characters yet. Find them in the book, or tap the speaker name while listening to add one.'
                : 'No characters yet. Open the book in the reader to find them.'));
            if (names.length > TOP) {
                const search = el('input', 'cast-search'); search.type = 'search'; search.placeholder = 'Find a character…'; search.value = filter;
                search.setAttribute('aria-label', 'Find a character');
                search.addEventListener('input', () => { filter = search.value; drawList(); });
                sec.append(search);
            }
            const listEl = el('div', 'cast-list');
            sec.append(listEl);
            const more = el('button', 'cast-btn cast-more'); more.type = 'button';
            more.addEventListener('click', () => { showAll = !showAll; drawList(); });
            sec.append(more);

            function drawList() {
                listEl.replaceChildren();
                const q = filter.trim().toLowerCase();
                const matching = q ? names.filter(n => n.toLowerCase().includes(q)) : names;
                const shown = q || showAll ? matching : matching.slice(0, TOP);
                const auto = autoVoices(cast, list, narratorFor(cast, list, ctx.serverDefault), ctx.lang);
                const touch = name => narratorVariant(name, narrVoice(), list, cast);
                for (const name of shown) {
                    const sel = el('select'); sel.dataset.character = name;
                    const light = modeOf(cast) === 'narrator';
                    fillSelect(sel, list, cast.characters?.[name], light ? `Automatic (${touch(name).label})` : `Automatic (${shortLabel(list, auto.voiceFor(name))})`);
                    sel.addEventListener('change', () => {
                        cast.characters ??= {};
                        if (sel.value) cast.characters[name] = sel.value; else delete cast.characters[name];
                        ctx.save(); ctx.changed?.('character', name); drawList();
                    });
                    sel.id = `cast-char-${FolioSpeakers.hash(name).toString(36)}`;
                    const r = row(name, sel, sampleButton(effective(sel, () => light ? touch(name).voice : auto.voiceFor(name)), () => `“Hello. My name is ${name}.”`, `Hear ${name}`,
                        () => ({ pitch: light && !sel.value ? touch(name).pitch : 0 })));
                    const lines = cast._ruleCounts?.[name] ?? cast.scan?.[name], g = (cast.gender?.[name] ?? cast._ruleGender?.[name]);
                    const t = aiTraits(cast, name);
                    const sound = t ? [t.age, t.voice].filter(Boolean).join(', ') : '';
                    const n = lines ?? t?.lines;
                    const info = [n ? `${n} line${n === 1 ? '' : 's'}` : null, g === 'm' ? 'he' : g === 'f' ? 'she' : null, sound ? `sounds ${sound}` : null].filter(Boolean).join(' · ');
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
            if (ctx.bookId) {
                // Start over: forget the characters and speakers found so far and look again.
                const b = el('button', 'cast-btn', 'Start over…');
                b.type = 'button'; b.id = 'cast-start-over';
                const confirmBox = el('div', 'cast-confirm'); confirmBox.hidden = true;
                const keepLabel = el('label', 'cast-toggle');
                const keep = el('input'); keep.type = 'checkbox'; keep.checked = true; keep.id = 'cast-start-over-keep';
                keepLabel.append(keep, el('span', null, 'Keep the voices I picked and the lines I fixed'));
                const go = el('button', 'cast-btn', 'Forget the characters and find them again'); go.type = 'button'; go.id = 'cast-start-over-go';
                const cancel = el('button', 'cast-btn', 'Cancel'); cancel.type = 'button';
                confirmBox.append(el('p', 'cast-note', 'This clears the character list and who says each line in this book, then finds them again.'), keepLabel, go, cancel);
                b.addEventListener('click', () => { confirmBox.hidden = false; b.hidden = true; });
                cancel.addEventListener('click', () => { confirmBox.hidden = true; b.hidden = false; });
                go.addEventListener('click', async () => {
                    go.disabled = true;
                    const res = await folio.api(`/api/books/${ctx.bookId}/listen-ai/reset?keep=${keep.checked}`, { method: 'POST' }).catch(() => null);
                    if (!res?.ok) { go.disabled = false; ctx.toast?.("Couldn't start over. Try again."); return; }
                    for (const k of ['scan', 'gender', 'scanned']) delete cast[k];
                    if (!keep.checked) { cast.characters = {}; cast.fixes = {}; }
                    attachAi(cast, null); cast._aiState = undefined;
                    attachRules(cast, await getRules(ctx.bookId));
                    ctx.save(); ctx.changed?.('reset'); ctx.toast?.('Starting over: finding the characters again.');
                    draw();
                });
                actions.append(b, confirmBox);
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
                await setDefaults({ voice: narratorFor(cast, list, ctx.serverDefault), dialogue: cast.dialogue ?? defaults?.dialogue ?? null, castOn: modeOf(cast) !== 'off', voiceMode: modeOf(cast) === 'off' ? (defaults?.voiceMode ?? 'narrator') : modeOf(cast) });
                ctx.toast?.('Saved as your defaults for every book.');
                draw();
            });
            actions.append(keep);
            sec.append(actions);
            sec.append(el('p', 'cast-note', (modeOf(cast) === 'narrator'
                ? 'Every character is read by your narrator with a light touch of their own: a little of another voice, a slightly higher or lower pitch, and sometimes the other accent. Turn variation down for less, or pick a voice to give someone their own. '
                : 'Busy characters get their own voice automatically; people with a line or two share a few background voices. Pick a voice to override. ')
                + 'If a line has the wrong speaker, tap the name above the text while listening; Folio remembers. Saved to your account.'));
            drawAi();
            drawPronunciations(narrVoice);
            drawStyled(narrVoice);
        };
        // The server's local AI: finds speakers the rules missed, the mood of each line, what main characters
        // sound like, and names that need a respelling. Runs in the background on the server.
        let aiTimer = null;
        function drawAi() {
            const st = cast._aiState;
            if (!ctx.bookId || !st?.ai?.enabled) return;
            const box = el('div', 'cast-ai');
            box.append(el('div', 'panel-head cast-head', 'AI help'));
            const job = st.job, res = st.result;
            const running = job && (job.status === 'queued' || job.status === 'running');
            const n = Object.keys(res?.lines ?? {}).length;
            let note;
            if (!st.ai.ready) note = 'The AI model is still downloading on the server.';
            else if (running) note = job.status === 'queued' ? 'Waiting its turn on the server…' : `${job.message ?? 'Working…'} ${Math.round((job.progress ?? 0) * 100)}%`;
            else if (job?.status === 'failed') note = `It stopped: ${job.error ?? 'something went wrong'}.`;
            else if (res?.complete) note = `Done: ${n} line${n === 1 ? '' : 's'} labelled in ${res.chapters} chapter${res.chapters === 1 ? '' : 's'}${res.characters?.length ? `, ${res.characters.length} character voices described` : ''}.`;
            else note = `Let the server read the book once and get all of it ready: ${st.ai.speakerPicks ? `who says the lines the rules miss, ${st.ai.moods ? 'how each line is said, ' : ''}` : ''}what the main characters sound like, ${st.ai.summaries ? 'which names need a respelling, and a summary and glossary of every chapter' : 'and which names need a respelling'}. It starts with the chapter you are in and runs in the background${st.ai.speakerPicks ? ' (a novel can take an hour or so)' : ''}; you can keep reading.`;
            box.append(el('p', 'cast-note', note));
            if (st.ai.ready && !running) {
                const b = el('button', 'cast-btn', res?.complete ? 'Run again on new chapters' : 'Prepare this book');
                b.type = 'button'; b.id = 'cast-ai-run';
                b.addEventListener('click', async () => {
                    b.disabled = true;
                    const href = ctx.spot?.()?.href;
                    const r = await folio.api(`/api/books/${ctx.bookId}/listen-ai${href ? `?href=${encodeURIComponent(href)}` : ''}`, { method: 'POST' }).catch(() => null);
                    if (!r?.ok) ctx.toast?.((await r?.json().catch(() => null))?.error ?? "Couldn't start it.");
                    await refreshAi();
                });
                box.append(b);
            }
            if (n && serverMoods) {
                const toggle = el('label', 'cast-toggle');
                const on = el('input'); on.type = 'checkbox'; on.id = 'cast-moods'; on.checked = moodsOn();
                on.addEventListener('change', async () => { await setDefaults({ moods: on.checked }); ctx.changed?.('moods'); });
                toggle.append(on, el('span', null, 'Match the mood of each line (angry, whispered…)'));
                box.append(toggle);
            }
            container.append(box);
            clearTimeout(aiTimer);
            if (running) aiTimer = setTimeout(() => container.isConnected && refreshAi(), 5000);
        }
        async function refreshAi() {
            const before = cast._ai?.chapters ?? 0, wasComplete = !!cast._ai?.complete;
            attachAi(cast, await getAi(ctx.bookId));
            if ((cast._ai?.chapters ?? 0) !== before || !!cast._ai?.complete !== wasComplete) ctx.changed?.('ai');
            draw();
        }

        // Names the voices get wrong: "Hermione" → "Her-my-oh-nee" or IPA in slashes.
        function drawPronunciations(narrVoice) {
            cast.pronounce ??= [];
            const box = el('details', 'cast-more');
            box.open = openSections.has('pron');
            box.addEventListener('toggle', () => box.open ? openSections.add('pron') : openSections.delete('pron'));
            box.append(el('summary', null, `Pronunciations${cast.pronounce.length ? ` (${cast.pronounce.length})` : ''}`));
            box.append(el('p', 'cast-note', 'For names the voice gets wrong in this book. Type how it sounds ("Her-my-oh-nee"), or IPA between slashes (/hɜːˈmaɪəni/) for server voices.'));
            const listEl = el('div', 'pron-list');
            const save = () => { cast.pronounce = cast.pronounce.filter(p => p.word?.trim() || p.say?.trim()); ctx.save(); };
            const addRow = p => {
                const r = el('div', 'pron-row');
                const word = el('input'); word.placeholder = 'Name or word'; word.value = p.word ?? ''; word.maxLength = 60; word.setAttribute('aria-label', 'Word');
                const say = el('input'); say.placeholder = 'Say it like'; say.value = p.say ?? ''; say.maxLength = 120; say.setAttribute('aria-label', 'Say it like');
                word.addEventListener('change', () => { p.word = word.value.trim(); save(); });
                say.addEventListener('change', () => { p.say = say.value.trim(); save(); });
                const hear = sampleButton(narrVoice, () => `${word.value.trim() || 'This'} looked up and smiled.`, 'Hear it',
                    () => ({ pronounce: [{ word: word.value, say: say.value }] }));
                const del = el('button', 'cast-sample', '×'); del.type = 'button'; del.title = 'Remove'; del.setAttribute('aria-label', 'Remove');
                del.addEventListener('click', () => { cast.pronounce = cast.pronounce.filter(x => x !== p); ctx.save(); r.remove(); });
                r.append(word, say, hear, del);
                listEl.append(r);
                return word;
            };
            cast.pronounce.forEach(addRow);
            const have = new Set(cast.pronounce.map(p => (p.word ?? '').toLowerCase()));
            const tips = (cast._ai?.pronounce ?? []).filter(t => !have.has(t.word.toLowerCase()) && !(cast.dismissedTips ?? []).includes(t.word));
            if (tips.length) {
                const sug = el('div', 'pron-suggest');
                sug.append(el('div', 'cast-note', 'Suggested by AI. Listen, then add the ones that sound right:'));
                for (const t of tips) {
                    const r = el('div', 'pron-row');
                    r.append(el('span', null, t.word), el('span', 'muted', t.say),
                        sampleButton(narrVoice, () => `${t.word} looked up and smiled.`, `Hear ${t.word}`, () => ({ pronounce: [t] })));
                    const add = el('button', 'cast-sample', '+'); add.type = 'button'; add.title = 'Add'; add.setAttribute('aria-label', `Add ${t.word}`);
                    add.addEventListener('click', () => { cast.pronounce.push({ word: t.word, say: t.say }); ctx.save(); draw(); });
                    const no = el('button', 'cast-sample', '×'); no.type = 'button'; no.title = 'Not needed'; no.setAttribute('aria-label', `Dismiss ${t.word}`);
                    no.addEventListener('click', () => { (cast.dismissedTips ??= []).push(t.word); ctx.save(); draw(); });
                    r.append(add, no);
                    sug.append(r);
                }
                box.append(sug);
                if (!box.open && tips.length) box.querySelector('summary').textContent += ` · ${tips.length} suggested`;
            }
            const add = el('button', 'cast-btn', '+ Add a pronunciation'); add.type = 'button'; add.id = 'pron-add';
            add.addEventListener('click', () => { const p = { word: '', say: '' }; cast.pronounce.push(p); addRow(p).focus(); });
            box.append(listEl, add);
            container.append(box);
        }

        // Italics and bold read differently: a blended voice, speed, volume and a light effect.
        function drawStyled(narrVoice) {
            const list = ctx.list;
            const s = styled();
            const box = el('details', 'cast-more');
            box.open = openSections.has('styled');
            box.addEventListener('toggle', () => box.open ? openSections.add('styled') : openSections.delete('styled'));
            box.append(el('summary', null, `Styled text (italics and bold)${s.on ? ': on' : ''}`));
            const persist = () => setDefaults({ styled: { on: s.on, italic: s.italic, bold: s.bold } }).then(() => ctx.changed?.('styled'));
            const toggle = el('label', 'cast-toggle');
            const on = el('input'); on.type = 'checkbox'; on.id = 'styled-on'; on.checked = s.on;
            on.addEventListener('change', () => { s.on = on.checked; persist(); draw(); });
            toggle.append(on, el('span', null, 'Read italics and bold in their own way'));
            box.append(toggle);
            box.append(el('p', 'cast-note', 'Long italic or bold passages (thoughts, letters, signs) get the treatment below; a single emphasised word stays as it is. Effects work with server voices. Saved to your account, for every book.'));
            if (s.on) for (const [key, title, demo] of [
                ['italic', 'Italics', 'I should never have opened that door, she thought.'],
                ['bold', 'Bold', 'KEEP OUT. Trespassers will be prosecuted.'],
            ]) {
                const st = s[key];
                const group = el('div', 'styled-group');
                group.append(el('div', 'panel-head cast-head', title));
                const voice = el('select'); voice.id = `styled-${key}-voice`;
                fillSelect(voice, list, st.voice, "The speaker's own voice");
                voice.addEventListener('change', () => { st.voice = voice.value; persist(); draw(); });
                group.append(row('Blend in', voice, sampleButton(narrVoice, () => demo, `Hear ${title.toLowerCase()}`, () => ({ style: st }))));
                const slider = (label, id, min, max, step, value, fmt, onInput) => {
                    const input = el('input'); input.type = 'range'; input.id = id;
                    Object.assign(input, { min, max, step }); input.value = value;
                    const out = el('span', 'styled-value', fmt(Number(value)));
                    input.addEventListener('input', () => { out.textContent = fmt(Number(input.value)); onInput(Number(input.value)); });
                    input.addEventListener('change', persist);
                    const wrap = el('div', 'styled-slider'); wrap.append(input, out);
                    group.append(row(label, wrap));
                };
                const pct = v => `${Math.round(v * 100)}%`;
                if (st.voice) slider('How much', `styled-${key}-mix`, 0.1, 1, 0.1, st.mix, v => v >= 0.95 ? 'All of it' : pct(v), v => st.mix = v);
                slider('Speed', `styled-${key}-speed`, -0.3, 0.3, 0.05, st.speed, v => v === 0 ? 'Same' : `${v > 0 ? '+' : '−'}${Math.round(Math.abs(v) * 100)}%`, v => st.speed = v);
                slider('Volume', `styled-${key}-volume`, 0.3, 1.5, 0.05, st.volume, pct, v => st.volume = v);
                const fx = el('select'); fx.id = `styled-${key}-effect`;
                for (const [v, label] of EFFECTS) { const o = el('option', null, label); o.value = v; fx.append(o); }
                fx.value = st.effect;
                fx.addEventListener('change', () => { st.effect = fx.value; persist(); });
                group.append(row('Effect', fx));
                box.append(group);
            }
            container.append(box);
        }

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
        if (ctx.bookId && cast.enabled && cast._rules === undefined) getRules(ctx.bookId).then(r => { attachRules(cast, r); draw(); });
        if (ctx.bookId && cast._aiState === undefined) getAi(ctx.bookId).then(st => { attachAi(cast, st); if (st?.result?.chapters) ctx.changed?.('ai'); draw(); });
        return { redraw: draw, scan };
    }

    return {
        getAi, attachAi, getRules, attachRules, moodFor, moodsOn, modeOf, narratorVariant, variation, sureOnly,
        masterVolume,
        sample, stopSample, styled, styleFor, mixVoice, rateFor, pronounce, applyEffect,
        server, options, deviceVoices, fillSelect, labelOf,
        getDefaults, setDefaults, defaults: () => defaults ?? {},
        getCast, saveCast, narratorFor, dialogueFor,
        autoVoices, ranked, scanInto, editor,
    };
})();
