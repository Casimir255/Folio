// Listen mode: reads the book aloud passage by passage, with a Kokoro voice from the Folio server
// or a voice built into this device. The page follows the voice and the passage being read is
// highlighted, so switching between reading and listening is instant in either direction.

// Splits text into speakable pieces: whole sentences, grouped up to maxLen characters.
window.FolioSpeechText = (() => {
    const segmenter = 'Segmenter' in Intl ? new Intl.Segmenter(undefined, { granularity: 'sentence' }) : null;
    function sentences(text) {
        if (segmenter) return [...segmenter.segment(text)].map(s => ({ start: s.index, end: s.index + s.segment.length }));
        const out = [];
        const re = /[^.!?…]+(?:[.!?…]+["'”’)\]]*|$)\s*/g;
        for (let m; (m = re.exec(text)) && m[0];) out.push({ start: m.index, end: m.index + m[0].length });
        return out;
    }
    // A sentence longer than maxLen is cut at commas or spaces.
    function cut(text, start, end, maxLen) {
        const out = [];
        while (end - start > maxLen) {
            const chunk = text.slice(start, start + maxLen);
            let at = Math.max(chunk.lastIndexOf(', '), chunk.lastIndexOf('; '), chunk.lastIndexOf(': '));
            if (at < maxLen * 0.4) at = chunk.lastIndexOf(' ');
            if (at < maxLen * 0.4) at = maxLen - 1;
            out.push({ start, end: start + at + 1 });
            start += at + 1;
        }
        if (end > start) out.push({ start, end });
        return out;
    }
    function split(text, maxLen = 320) {
        const pieces = [];
        let group = null;
        for (const s of sentences(text).flatMap(s => cut(text, s.start, s.end, maxLen))) {
            if (group && s.end - group.start <= maxLen) group.end = s.end;
            else { if (group) pieces.push(group); group = { ...s }; }
        }
        if (group) pieces.push(group);
        return pieces
            .map(p => {
                // Trim whitespace off both ends but keep offsets pointing at the real text.
                const raw = text.slice(p.start, p.end);
                const lead = raw.length - raw.trimStart().length;
                const t = raw.trim();
                return { start: p.start + lead, end: p.start + lead + t.length, text: t.replace(/\s+/g, ' ') };
            })
            .filter(p => /[\p{L}\p{N}]/u.test(p.text));
    }
    return { split };
})();

(() => {
    const $ = id => document.getElementById(id);
    const bar = $('listen-bar');
    const button = $('listen-btn');
    if (!bar || !button) return;

    const bookId = document.body.dataset.bookId;
    const prefsKey = 'folio.listen';
    const prefs = Object.assign({ voice: null, speed: 1 }, JSON.parse(localStorage.getItem(prefsKey) || '{}'));
    const savePrefs = () => localStorage.setItem(prefsKey, JSON.stringify(prefs));
    const MAX_LEN = 320;           // characters per passage
    const PREFETCH = 3;            // passages fetched ahead from the server

    let adapter = null;
    let items = [], index = 0;
    let playing = false;           // the user wants sound
    let run = 0;                   // bumps on every jump, so stale loops stop
    let moving = 0;                // > 0 while listen mode itself is turning pages
    async function ownMove(fn) {
        moving++;
        try { return await fn(); } finally { setTimeout(() => moving--, 400); }
    }
    let server = { available: false, voices: [], defaultVoice: null };
    let sleepAt = null, sleepAtChapterEnd = false;
    let pausedIndex = null;        // passage whose server audio is paused part-way

    // ---------- engines ----------
    const audio = new Audio();
    audio.preload = 'auto';
    if ('preservesPitch' in audio) audio.preservesPitch = true;

    const kokoro = {
        cache: new Map(),            // "voice|text" -> Promise<object URL>
        ready: new Set(),            // keys whose audio has arrived
        isReady(item, voice) { return this.ready.has(`${voice}|${item.text}`); },
        fetch(item, voice) {
            const key = `${voice}|${item.text}`;
            if (!this.cache.has(key)) {
                const p = folio.api('/api/tts/speech', {
                    method: 'POST', headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ text: item.text, voice }),
                }).then(async res => {
                    if (!res.ok) throw new Error((await res.json().catch(() => ({}))).detail ?? `The server answered ${res.status}.`);
                    const url = URL.createObjectURL(await res.blob());
                    this.ready.add(key);
                    return url;
                });
                p.catch(() => this.cache.delete(key));
                this.cache.set(key, p);
                // Keep memory in check: forget the oldest clips.
                if (this.cache.size > 40) {
                    const [oldKey, oldUrl] = this.cache.entries().next().value;
                    this.cache.delete(oldKey);
                    this.ready.delete(oldKey);
                    oldUrl.then(u => URL.revokeObjectURL(u)).catch(() => { });
                }
            }
            return this.cache.get(key);
        },
        speak(item, voice, onProgress) {
            return new Promise(async (resolve, reject) => {
                let url;
                try { url = await this.fetch(item, voice); } catch (e) { reject(e); return; }
                if (!playing) { resolve('stopped'); return; }
                const done = result => { cleanup(); resolve(result); };
                const onEnd = () => done('ended');
                const onError = () => { cleanup(); reject(new Error('This passage could not be played.')); };
                const onTime = () => audio.duration && onProgress(audio.currentTime / audio.duration);
                const cleanup = () => {
                    audio.removeEventListener('ended', onEnd);
                    audio.removeEventListener('error', onError);
                    audio.removeEventListener('timeupdate', onTime);
                    this.cancel = null;
                };
                this.cancel = () => { audio.pause(); done('stopped'); };
                audio.addEventListener('ended', onEnd);
                audio.addEventListener('error', onError);
                audio.addEventListener('timeupdate', onTime);
                audio.src = url;
                audio.playbackRate = prefs.speed;
                audio.play().catch(e => { if (e.name !== 'AbortError') onError(); });
            });
        },
        prefetch(list, voice) { list.forEach(it => this.fetch(it, voice).catch(() => { })); },
        stop() { this.cancel?.(); },
        pause() { audio.pause(); },
        resume() { audio.play().catch(() => { }); return true; },
        setSpeed(s) { audio.playbackRate = s; },
    };

    const synth = window.speechSynthesis;
    const device = {
        voices: () => synth ? synth.getVoices() : [],
        speak(item, voiceUri, onProgress) {
            return new Promise((resolve, reject) => {
                if (!synth) { reject(new Error('This browser has no built-in voices.')); return; }
                // Some engines stop after about 15 seconds of one utterance, so speak short pieces.
                const parts = FolioSpeechText.split(item.text, 160).map(p => p.text);
                const voice = this.voices().find(v => v.voiceURI === voiceUri) ?? null;
                let i = 0, stopped = false;
                this.cancel = () => { stopped = true; synth.cancel(); resolve('stopped'); };
                const next = () => {
                    if (stopped) return;
                    if (i >= parts.length) { this.cancel = null; resolve('ended'); return; }
                    const u = new SpeechSynthesisUtterance(parts[i]);
                    if (voice) { u.voice = voice; u.lang = voice.lang; }
                    u.rate = Math.min(prefs.speed, 3);
                    u.onend = () => { i++; onProgress(i / parts.length); next(); };
                    u.onerror = e => {
                        if (stopped || e.error === 'interrupted' || e.error === 'canceled') return;
                        this.cancel = null;
                        reject(new Error(`The device voice stopped (${e.error}).`));
                    };
                    synth.speak(u);
                };
                synth.cancel();
                next();
            });
        },
        prefetch() { },
        stop() { this.cancel?.(); },
        pause() { this.stop(); },
        resume() { return false; },     // device voices restart the passage instead of resuming
        setSpeed() { return 'restart'; },
    };

    const engineFor = v => v?.startsWith('k:') ? kokoro : device;
    const voiceId = v => v?.slice(2) ?? null;

    // ---------- character voices ----------
    // Saved per book on the server: { enabled, dialogue, characters: { name: voice }, fixes: { quoteKey: name }, scan: { name: lines } }.
    // In fixes, '' means "read by the narrator" and '?' means "unknown speaker".
    let cast = { enabled: false, dialogue: null, characters: {}, fixes: {}, scan: {} };
    let castLoaded = null;
    let kokoroDown = false;        // the server voice failed: use the narrator's device voice for everyone
    function loadCast() {
        castLoaded ??= folio.api(`/api/books/${bookId}/cast`)
            .then(r => r.ok ? r.json() : {})
            .then(c => { cast = Object.assign(cast, c ?? {}); cast.characters ??= {}; cast.fixes ??= {}; cast.scan ??= {}; cast.gender ??= {}; })
            .catch(() => { });
        return castLoaded;
    }
    let saveTimer;
    function saveCast() {
        clearTimeout(saveTimer);
        saveTimer = setTimeout(() => {
            folio.api(`/api/books/${bookId}/cast`, {
                method: 'PUT', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(cast),
            }).then(r => { if (!r.ok) FolioReader.toast("Character voices couldn't be saved."); })
              .catch(() => FolioReader.toast("Character voices couldn't be saved (offline?)."));
        }, 500);
    }
    const knownVoice = v => !!v && [...voiceSelect.options].some(o => o.value === v) && !(kokoroDown && v.startsWith('k:'));

    // Who says this passage: a name, '' for the narrator, or null when nobody knows.
    function speakerOf(item) {
        if (item?.kind !== 'quote') return '';
        const fix = item.key != null ? cast.fixes[item.key] : undefined;
        if (fix !== undefined) return fix === '?' ? null : fix;
        return item.speaker ?? null;
    }
    function voiceFor(item) {
        if (!cast.enabled || item?.kind !== 'quote') return prefs.voice;
        const who = speakerOf(item);
        if (who === '') return prefs.voice;
        const own = who ? cast.characters[who] : null;
        if (knownVoice(own)) return own;
        const automatic = who ? autoVoice(who) : null;
        if (knownVoice(automatic)) return automatic;
        if (knownVoice(cast.dialogue)) return cast.dialogue;
        return prefs.voice;
    }
    function prefetchAhead(list) {
        for (const it of list) {
            const v = voiceFor(it);
            if (engineFor(v) === kokoro) kokoro.fetch(it, voiceId(v)).catch(() => { });
        }
    }

    // ---------- the bar ----------
    const playBtn = $('listen-play'), caption = $('listen-caption'), status = $('listen-status');
    const voiceSelect = $('listen-voice'), speedSelect = $('listen-speed'), sleepSelect = $('listen-sleep');

    function setStatus(text) { status.textContent = text ?? ''; status.hidden = !text; }
    let currentVoice = null;       // the voice of the passage being read
    // A spinner on the play button while the first audio is on its way.
    function setLoading(on) {
        playBtn.classList.toggle('loading', !!on && playing);
        playBtn.setAttribute('aria-busy', String(!!on && playing));
    }
    audio.addEventListener('playing', () => setLoading(false));
    function reflect() {
        playBtn.textContent = playing ? '❚❚' : '▶';
        playBtn.setAttribute('aria-label', playing ? 'Pause' : 'Play');
        playBtn.title = playing ? 'Pause (k)' : 'Play (k)';
        button.setAttribute('aria-pressed', String(!bar.hidden));
        if ('mediaSession' in navigator) navigator.mediaSession.playbackState = playing ? 'playing' : 'paused';
    }

    function fillVoices() {
        const lang = (adapter?.speech.language?.() || document.documentElement.lang || navigator.language || 'en').slice(0, 2).toLowerCase();
        voiceSelect.replaceChildren();
        const group = (label, options) => {
            if (!options.length) return;
            const g = document.createElement('optgroup');
            g.label = label;
            for (const [value, text] of options) {
                const o = document.createElement('option');
                o.value = value; o.textContent = text;
                g.appendChild(o);
            }
            voiceSelect.appendChild(g);
        };
        if (server.available) {
            group('Folio server (Kokoro)', server.voices.map(v => [`k:${v.id}`, `${v.name} · ${v.language}${v.gender ? `, ${v.gender}` : ''}`]));
        }
        const local = device.voices()
            .slice().sort((a, b) => (b.lang.toLowerCase().startsWith(lang) - a.lang.toLowerCase().startsWith(lang)) || a.name.localeCompare(b.name));
        group('This device', local.map(v => [`d:${v.voiceURI}`, `${v.name} · ${v.lang}${v.localService ? '' : ' (online)'}`]));

        const values = [...voiceSelect.options].map(o => o.value);
        if (!values.length) {
            const o = document.createElement('option');
            o.textContent = 'No voices available';
            voiceSelect.appendChild(o);
            voiceSelect.disabled = true;
            return;
        }
        voiceSelect.disabled = false;
        let pick = values.includes(prefs.voice) ? prefs.voice : null;
        if (!pick && server.available && server.defaultVoice) pick = `k:${server.defaultVoice}`;
        if (!pick) {
            const match = local.find(v => v.lang.toLowerCase().startsWith(lang) && v.default) ?? local.find(v => v.lang.toLowerCase().startsWith(lang)) ?? local[0];
            pick = match ? `d:${match.voiceURI}` : values[0];
        }
        voiceSelect.value = pick;
        prefs.voice = pick;
    }

    let voicesLoaded = null;
    function loadServerVoices() {
        voicesLoaded ??= fetchServerVoices();
        return voicesLoaded;
    }
    async function fetchServerVoices() {
        try {
            const res = await folio.api('/api/tts');
            if (res.ok) server = await res.json();
        } catch { /* offline: device voices only */ }
        fillVoices();
    }
    synth?.addEventListener?.('voiceschanged', fillVoices);

    // ---------- playing ----------
    function setMedia() {
        if (!('mediaSession' in navigator)) return;
        navigator.mediaSession.metadata = new MediaMetadata({
            title: document.querySelector('.reader-title .t')?.textContent ?? 'Folio',
            artist: document.getElementById('chapter-label')?.textContent ?? '',
            artwork: [{ src: `/api/books/${bookId}/cover`, sizes: '512x512' }],
        });
    }

    function stopSound() {
        run++;
        pausedIndex = null;
        kokoro.stop();
        device.stop();
    }

    let retries = 0;
    async function loop(token) {
        while (playing && token === run) {
            if (sleepAt && Date.now() >= sleepAt) { pause('Sleep timer: stopped.'); return; }
            let item = items[index];
            if (!item) {
                if (sleepAtChapterEnd) { pause('Sleep timer: stopped at the end of the chapter.'); return; }
                setStatus('Turning the page…');
                const next = await ownMove(() => adapter.speech.nextSection(MAX_LEN));
                if (token !== run) return;
                if (!next?.length) { pause('The end. 📖'); adapter.speech.clear(); return; }
                items = next; index = 0;
                continue;
            }
            await ownMove(() => adapter.speech.show(item));
            if (token !== run) return;
            caption.textContent = item.text;
            showSpeaker(item);
            const voice = voiceFor(item), engine = engineFor(voice);
            currentVoice = voice;
            prefetchAhead(items.slice(index + 1, index + 1 + PREFETCH));
            const waiting = engine === kokoro && !kokoro.isReady(item, voiceId(voice));
            setStatus(waiting ? 'Preparing voice…' : null);
            setLoading(waiting);
            try {
                const result = await engine.speak(item, voiceId(voice), f => {
                    if (token !== run) return;
                    setStatus(null);
                    setLoading(false);
                    moving++;
                    const turned = adapter.speech.followAlong(item, f);
                    setTimeout(() => moving--, turned ? 600 : 0);
                });
                if (token !== run || result === 'stopped') return;
                index++;
                retries = 0;
            } catch (e) {
                if (token !== run) return;
                console.warn(e);
                // One more try first: a busy server can drop a request now and then.
                if (engine === kokoro && retries++ < 1) { await new Promise(r => setTimeout(r, 800)); continue; }
                retries = 0;
                // Server voice failed: fall back to a device voice rather than going silent.
                const fallback = engine === kokoro && device.voices()[0];
                if (fallback) {
                    FolioReader.toast("The server voice didn't answer, so this device's voice is reading for now.");
                    kokoroDown = true;
                    const local = [...voiceSelect.options].find(o => o.value.startsWith('d:'));
                    if (local) { prefs.voice = local.value; voiceSelect.value = local.value; }
                    continue;
                }
                setLoading(false);
                pause(e.message || 'Narration stopped.');
                return;
            }
        }
    }

    async function startFromPage() {
        const here = await adapter.speech.fromHere(MAX_LEN);
        items = here.items; index = here.index;
    }

    async function play() {
        await loadServerVoices();
        if (voiceSelect.disabled) { setStatus('No voices: set up Kokoro on the admin page, or use a browser with built-in voices.'); return; }
        const engine = engineFor(currentVoice ?? prefs.voice);
        // Paused mid-passage on the server voice, still on the same page: just carry on.
        if (!playing && engine === kokoro && pausedIndex === index && audio.paused && !audio.ended && items[index] && adapter.speech.isVisible(items[index])) {
            playing = true; reflect();
            pausedIndex = null;
            kokoro.resume();
            // The original speak() promise is still waiting for "ended", which continues the loop.
            return;
        }
        pausedIndex = null;
        stopSound();
        playing = true;
        reflect();
        setLoading(true);
        setMedia();
        await loadCast();
        if (!items.length || !items[index] || !adapter.speech.isVisible(items[index])) await startFromPage();
        if (!items.length) {
            // Nothing on this page (an image, say): move on to the next section.
            items = []; index = 0;
        }
        loop(run);
    }

    function pause(message) {
        playing = false;
        setLoading(false);
        if (engineFor(currentVoice ?? prefs.voice) === kokoro && !audio.paused && kokoro.cancel) { kokoro.pause(); pausedIndex = index; }
        else stopSound();
        if (message) setStatus(message);
        reflect();
    }

    function restartCurrent() {
        if (!playing) return;
        stopSound();
        loop(run);
    }

    function skip(delta) {
        if (!items.length) return;
        index = Math.max(0, Math.min(items.length - 1, index + delta));
        stopSound();
        if (playing) loop(run);
        else { ownMove(() => adapter.speech.show(items[index])); caption.textContent = items[index].text; showSpeaker(items[index]); }
    }

    // A page turned by the reader while listening: carry on from there.
    let jumpTimer;
    FolioReader.onRelocated(() => {
        if (!playing || moving > 0) return;
        clearTimeout(jumpTimer);
        jumpTimer = setTimeout(async () => {
            if (!playing || moving > 0) return;
            if (items[index] && adapter.speech.isVisible(items[index])) return;
            stopSound();
            await startFromPage();
            loop(run);
        }, 350);
    });

    // ---------- controls ----------
    function openBar() {
        bar.hidden = false;
        if (!localStorage.getItem('folio.listen.tipShown')) {
            FolioReader.toast('Tip: tap any sentence to start reading from there.');
            localStorage.setItem('folio.listen.tipShown', '1');
        }
        FolioReader.closePanels();
        reflect();
        loadServerVoices();
        loadCast();
        // The reading area changed size; let the book re-lay itself out.
        window.dispatchEvent(new Event('resize'));
    }
    function closeBar() {
        pause();
        stopSound();
        adapter?.speech.clear();
        hideSpeakerMenu();
        bar.hidden = true;
        reflect();
        window.dispatchEvent(new Event('resize'));
    }

    button.addEventListener('click', async () => {
        if (!bar.hidden) { closeBar(); return; }
        openBar();
        // Let the book finish laying out in the smaller space before finding the first passage.
        await new Promise(r => setTimeout(r, 400));
        play();
    });
    $('listen-close').addEventListener('click', closeBar);
    playBtn.addEventListener('click', () => (playing ? pause() : play()));
    $('listen-prev').addEventListener('click', () => skip(-1));
    $('listen-next').addEventListener('click', () => skip(1));

    speedSelect.value = String(prefs.speed);
    if (speedSelect.value !== String(prefs.speed)) { prefs.speed = 1; speedSelect.value = '1'; }
    speedSelect.addEventListener('change', () => {
        prefs.speed = Number(speedSelect.value);
        savePrefs();
        kokoro.setSpeed(prefs.speed);
        if (engineFor(currentVoice ?? prefs.voice) === device) restartCurrent();
    });
    voiceSelect.addEventListener('change', () => {
        prefs.voice = voiceSelect.value;
        kokoroDown = false;
        savePrefs();
        if (playing) restartCurrent(); else stopSound();
    });
    sleepSelect.addEventListener('change', () => {
        const v = sleepSelect.value;
        sleepAtChapterEnd = v === 'chapter';
        sleepAt = /^\d+$/.test(v) ? Date.now() + Number(v) * 60000 : null;
        setStatus(v === 'off' ? null : v === 'chapter' ? 'Stops at the end of this chapter.' : `Stops in ${v} minutes.`);
    });

    document.addEventListener('keydown', e => {
        if (bar.hidden || e.target.closest?.('input, textarea, select')) return;
        if (e.key === 'k') { e.preventDefault(); playing ? pause() : play(); }
    });

    if ('mediaSession' in navigator) {
        navigator.mediaSession.setActionHandler('play', () => play());
        navigator.mediaSession.setActionHandler('pause', () => pause());
        navigator.mediaSession.setActionHandler('nexttrack', () => skip(1));
        navigator.mediaSession.setActionHandler('previoustrack', () => skip(-1));
    }

    window.addEventListener('pagehide', () => { stopSound(); });

    FolioReader.ready.then(a => {
        adapter = a;
        if (!a.speech) { button.hidden = true; return; }
        button.hidden = false;
        loadServerVoices();
    });

    // Start reading at a tapped or selected spot: { location, quote }.
    async function startAt(target) {
        if (!adapter?.speech || !target?.location) return;
        if (bar.hidden) openBar();
        await loadServerVoices();
        if (voiceSelect.disabled) { setStatus('No voices: set up Kokoro on the admin page, or use a browser with built-in voices.'); return; }
        stopSound();
        playing = true;
        reflect();
        setLoading(true);
        setMedia();
        await loadCast();
        const here = await ownMove(() => adapter.speech.at(target.location, MAX_LEN, target.quote));
        items = here.items; index = here.index;
        loop(run);
    }

    // ---------- who's speaking (tap to fix) ----------
    const chip = $('listen-speaker'), menu = $('speaker-menu');
    let chipItem = null;
    function showSpeaker(item) {
        chipItem = item;
        if (!chip) return;
        if (!cast.enabled || item?.kind !== 'quote') { chip.hidden = true; return; }
        const who = speakerOf(item);
        chip.hidden = false;
        chip.textContent = who === '' ? 'Narrator' : who ?? 'Unknown speaker';
        chip.classList.toggle('unknown', who == null);
    }
    function hideSpeakerMenu() { if (menu) menu.hidden = true; }
    function fixSpeaker(item, who) {
        if (!item?.key) return;
        cast.fixes[item.key] = who;
        if (who && who !== '?') cast.scan[who] ??= 1;
        saveCast();
        hideSpeakerMenu();
        showSpeaker(item);
        renderCast();
        FolioReader.toast(who === '' ? 'This line is read by the narrator now.' : who === '?' ? 'This line uses the dialogue voice now.' : `Got it: ${who} says this.`);
        if (playing && items[index] === item) restartCurrent();
    }
    function openSpeakerMenu() {
        const item = chipItem;
        if (!menu || !item) return;
        menu.replaceChildren();
        const head = document.createElement('div');
        head.className = 'speaker-menu-head';
        head.textContent = 'Who says this?';
        menu.appendChild(head);
        const add = (label, who, current) => {
            const b = document.createElement('button');
            b.type = 'button'; b.setAttribute('role', 'menuitem');
            b.textContent = label;
            if (current) b.classList.add('current');
            b.addEventListener('click', () => fixSpeaker(item, who));
            menu.appendChild(b);
        };
        const now = speakerOf(item);
        for (const name of ranked().slice(0, 12)) add(name, name, now === name);
        if (now && !ranked().slice(0, 12).includes(now)) add(now, now, true);
        add('Narrator', '', now === '');
        add('Unknown (dialogue voice)', '?', now == null);
        const form = document.createElement('form');
        form.className = 'speaker-new';
        const input = document.createElement('input');
        input.placeholder = 'Someone else…'; input.maxLength = 60; input.setAttribute('aria-label', 'New character name');
        const ok = document.createElement('button');
        ok.type = 'submit'; ok.textContent = 'Add';
        form.append(input, ok);
        form.addEventListener('submit', e => {
            e.preventDefault();
            const name = input.value.trim().replace(/\s+/g, ' ');
            if (name) fixSpeaker(item, name);
        });
        menu.appendChild(form);
        menu.hidden = false;
    }
    chip?.addEventListener('click', e => { e.stopPropagation(); menu.hidden ? openSpeakerMenu() : hideSpeakerMenu(); });
    document.addEventListener('click', e => { if (menu && !menu.hidden && !menu.contains(e.target) && e.target !== chip) hideSpeakerMenu(); });
    document.addEventListener('keydown', e => { if (e.key === 'Escape') hideSpeakerMenu(); });

    // ---------- the character voices panel ----------
    const castBody = $('cast-body');
    let scanning = null;
    const MAX_CHARACTERS = 500;

    function voiceLabel(v) { return [...voiceSelect.options].find(o => o.value === v)?.textContent ?? 'none'; }
    function voiceOptions(select, blankLabel, value) {
        select.replaceChildren();
        const blank = document.createElement('option');
        blank.value = ''; blank.textContent = blankLabel;
        select.appendChild(blank);
        for (const g of voiceSelect.querySelectorAll('optgroup')) select.appendChild(g.cloneNode(true));
        select.value = value && [...select.options].some(o => o.value === value) ? value : '';
    }

    // Automatic voices. Every character without a voice of the reader's choosing gets one from a
    // hash of their name, so it stays the same from visit to visit. The busiest speakers get voices
    // of their own (no two alike while there are enough), matched to gender when the book makes it
    // clear; people with only a line or two share a few background voices.
    const BACKGROUND_PER_GENDER = 2, MAIN_LINES = 3;
    const voiceGender = v => {
        if (v.startsWith('k:')) return { f: 'f', m: 'm' }[v[3]] ?? null;
        const name = voiceLabel(v).toLowerCase();
        return /female|woman|girl|samantha|zira|victoria|karen|moira|tessa|fiona|susan|hazel|aria|jenny/.test(name) ? 'f'
            : /\bmale\b|\bman\b|daniel|david|mark|alex|fred|george|guy|ryan|james/.test(name) ? 'm' : null;
    };
    let autoCache = { key: null, map: new Map(), background: { m: [], f: [], x: [] } };
    function ranked() {
        const names = new Set([...Object.keys(cast.characters), ...Object.keys(cast.scan ?? {})]);
        return [...names].sort((a, b) => ((cast.scan?.[b] ?? 0) - (cast.scan?.[a] ?? 0)) || a.localeCompare(b));
    }
    function computeAuto() {
        const options = [...voiceSelect.options].map(o => o.value).filter(v => v && v.includes(':') && !(kokoroDown && v.startsWith('k:')));
        const key = JSON.stringify([options.length, kokoroDown, prefs.voice, cast.dialogue, cast.characters, cast.scan, cast.gender]);
        if (autoCache.key === key) return autoCache;
        const lang = (adapter?.speech.language?.() || document.documentElement.lang || 'en').slice(0, 2).toLowerCase();
        const kokoroLang = { en: 'ab', es: 'e', fr: 'f', hi: 'h', it: 'i', ja: 'j', pt: 'p', zh: 'z' }[lang] ?? '';
        const devLang = v => [...voiceSelect.options].find(o => o.value === v)?.textContent.includes(`· ${lang}`);
        const serverVoices = options.filter(v => v.startsWith('k:'));
        let pool = serverVoices.length ? serverVoices : options;
        const fits = pool.filter(v => v.startsWith('k:') ? (!kokoroLang || kokoroLang.includes(v[2])) : devLang(v));
        if (fits.length) pool = fits;
        const others = pool.filter(v => v !== prefs.voice && v !== cast.dialogue);
        if (others.length) pool = others;
        const by = g => pool.filter(v => voiceGender(v) === g);
        const background = { m: by('m').slice(-BACKGROUND_PER_GENDER), f: by('f').slice(-BACKGROUND_PER_GENDER) };
        background.x = [...background.m, ...background.f];
        if (!background.x.length) background.x = pool.slice(-BACKGROUND_PER_GENDER);
        // With only a handful of voices, everyone shares the whole set instead.
        const reserved = new Set(pool.length >= 8 ? background.x : []);
        const main = pool.filter(v => !reserved.has(v));
        const mainBy = g => main.filter(v => voiceGender(v) === g);
        const used = new Set(Object.values(cast.characters).filter(Boolean));
        const map = new Map();
        for (const name of ranked()) {
            if (cast.characters[name]) continue;
            const g = cast.gender?.[name] ?? null;
            const lines = cast.scan?.[name] ?? 0;
            if (lines >= MAIN_LINES) {
                let list = g ? mainBy(g) : main;
                if (!list.length) list = main.length ? main : pool;
                if (!list.length) continue;
                const startAt = FolioSpeakers.hash(name) % list.length;
                let pick = list[startAt];
                for (let i = 0; i < list.length; i++) {
                    const v = list[(startAt + i) % list.length];
                    if (!used.has(v)) { pick = v; break; }
                }
                used.add(pick);
                map.set(name, pick);
            } else {
                const list = (g && background[g].length ? background[g] : background.x);
                if (list.length) map.set(name, list[FolioSpeakers.hash(name) % list.length]);
            }
        }
        autoCache = { key, map, background };
        return autoCache;
    }
    function autoVoice(name) {
        const a = computeAuto();
        if (a.map.has(name)) return a.map.get(name);
        // Someone the scan didn't find: a background voice.
        const g = FolioSpeakers.gender(name, null);
        const list = g && a.background[g].length ? a.background[g] : a.background.x;
        return list.length ? list[FolioSpeakers.hash(name) % list.length] : null;
    }

    async function scanBook() {
        if (scanning || !adapter?.speech.scanSpeakers) return;
        scanning = adapter.speech.scanSpeakers(f => {
            const progress = castBody.querySelector('.cast-progress');
            if (progress) progress.textContent = `Reading the book for speakers… ${Math.round(f * 100)}%`;
        });
        renderCast();
        try {
            const tally = await scanning;
            const found = [...tally].filter(([, t]) => t.tagged >= 1)
                .sort((a, b) => b[1].lines - a[1].lines).slice(0, MAX_CHARACTERS);
            cast.scan = Object.fromEntries(found.map(([name, t]) => [name, t.lines]));
            for (const name of Object.keys(cast.characters)) cast.scan[name] ??= tally.get(name)?.lines ?? 0;
            cast.gender = Object.fromEntries(found.map(([name, t]) => [name, FolioSpeakers.gender(name, t)]).filter(([, g]) => g));
            cast.scanned = new Date().toISOString();
            saveCast();
            FolioReader.toast(found.length ? `Found ${found.length} character${found.length === 1 ? '' : 's'}.` : 'No named speakers found.');
        } catch (e) {
            console.warn(e);
            FolioReader.toast("Couldn't read the whole book for speakers.");
        } finally { scanning = null; renderCast(); }
    }

    let showAll = false, filter = '';
    const TOP = 10;
    function renderCast() {
        if (!castBody) return;
        castBody.replaceChildren();
        const el = (tag, cls, text) => { const e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; };

        const toggle = el('label', 'cast-toggle');
        const box = el('input'); box.type = 'checkbox'; box.checked = !!cast.enabled; box.id = 'cast-enabled';
        toggle.append(box, el('span', null, 'Give characters their own voices'));
        box.addEventListener('change', () => {
            cast.enabled = box.checked;
            if (cast.enabled && !Object.keys(cast.scan ?? {}).length && !scanning) scanBook();
            saveCast(); renderCast(); showSpeaker(items[index]);
            if (playing) restartCurrent();
        });
        castBody.appendChild(toggle);

        castBody.appendChild(el('p', 'cast-note', `Narrator: ${voiceLabel(prefs.voice)}. Change it with the voice menu in the listen bar.`));

        const row = (label, select) => { const r = el('label', 'cast-row'); r.append(el('span', 'cast-name', label), select); return r; };
        const dialogue = el('select'); dialogue.id = 'cast-dialogue';
        voiceOptions(dialogue, 'Same as narrator', cast.dialogue);
        dialogue.addEventListener('change', () => { cast.dialogue = dialogue.value || null; saveCast(); renderCast(); if (playing) restartCurrent(); });
        castBody.appendChild(row('Unknown speakers', dialogue));

        const names = ranked();
        castBody.appendChild(el('div', 'panel-head', names.length ? `Characters (${names.length})` : 'Characters'));
        if (scanning) castBody.appendChild(el('p', 'cast-note cast-progress', 'Reading the book for speakers…'));
        if (!names.length && !scanning) castBody.appendChild(el('p', 'cast-note', 'No characters yet. Find them in the book, or tap the speaker name while listening to add one.'));

        if (names.length > TOP) {
            const search = el('input', 'cast-search'); search.type = 'search'; search.placeholder = 'Find a character…'; search.value = filter;
            search.setAttribute('aria-label', 'Find a character');
            search.addEventListener('input', () => { filter = search.value; drawList(); });
            castBody.appendChild(search);
        }
        const list = el('div', 'cast-list');
        castBody.appendChild(list);
        const more = el('button', 'cast-btn cast-more'); more.type = 'button';
        more.addEventListener('click', () => { showAll = !showAll; drawList(); });
        castBody.appendChild(more);

        function drawList() {
            list.replaceChildren();
            const q = filter.trim().toLowerCase();
            const matching = q ? names.filter(n => n.toLowerCase().includes(q)) : names;
            const shown = q || showAll ? matching : matching.slice(0, TOP);
            const auto = computeAuto().map;
            for (const name of shown) {
                const sel = el('select'); sel.dataset.character = name;
                voiceOptions(sel, `Automatic (${voiceLabel(auto.get(name) ?? autoVoice(name)).split(' · ')[0]})`, cast.characters[name]);
                sel.addEventListener('change', () => {
                    if (sel.value) cast.characters[name] = sel.value; else delete cast.characters[name];
                    saveCast();
                    drawList();
                    if (playing && speakerOf(items[index]) === name) restartCurrent();
                });
                const lines = cast.scan?.[name];
                const r = row(name, sel);
                const g = cast.gender?.[name];
                const info = [lines ? `${lines} line${lines === 1 ? '' : 's'}` : null, g === 'm' ? 'he' : g === 'f' ? 'she' : null].filter(Boolean).join(' · ');
                if (info) r.querySelector('.cast-name').append(el('small', 'muted', info));
                list.appendChild(r);
            }
            if (q && !matching.length) list.appendChild(el('p', 'cast-note', 'Nobody by that name.'));
            more.hidden = !!q || names.length <= TOP;
            more.textContent = showAll ? 'Show fewer' : `Show all ${names.length}`;
        }
        drawList();

        const actions = el('div', 'cast-actions');
        const scanBtn = el('button', 'cast-btn', Object.keys(cast.scan ?? {}).length ? 'Find characters again' : 'Find characters');
        scanBtn.type = 'button'; scanBtn.id = 'cast-scan'; scanBtn.disabled = !!scanning;
        scanBtn.addEventListener('click', scanBook);
        actions.append(scanBtn);
        if (Object.keys(cast.characters).length) {
            const reset = el('button', 'cast-btn', 'Use automatic voices for everyone');
            reset.type = 'button'; reset.id = 'cast-reset';
            reset.addEventListener('click', () => { cast.characters = {}; saveCast(); renderCast(); if (playing) restartCurrent(); });
            actions.append(reset);
        }
        castBody.appendChild(actions);
        castBody.appendChild(el('p', 'cast-note', 'Busy characters get their own voice automatically; people with a line or two share a few background voices. Pick a voice to override. If a line has the wrong speaker, tap the name above the text to fix it; Folio remembers.'));
    }
    $('listen-cast')?.addEventListener('click', async () => {
        await Promise.all([loadServerVoices(), loadCast()]);
        renderCast();
    });

    // Used by the readers (tap to listen) and by tests.
    window.folioListen = { isOpen: () => !bar.hidden, startAt, state: () => ({ playing, index, count: items.length, voice: prefs.voice, currentVoice, loading: playBtn.classList.contains('loading'), kind: items[index]?.kind ?? null, speaker: items[index] ? speakerOf(items[index]) : null, cast, rate: audio.playbackRate, item: items[index]?.text ?? null }) };
})();
