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
        isReady(item, voice) { return this.ready.has(`${voice}|${spoken(item, true)}`); },
        fetch(item, voice) {
            const text = spoken(item, true);
            const key = `${voice}|${text}`;
            if (!this.cache.has(key)) {
                const p = folio.api('/api/tts/speech', {
                    method: 'POST', headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ text, voice }),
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
                const style = styleOf(item);
                const pitch = pitchOf(item);
                if ('preservesPitch' in audio) audio.preservesPitch = !pitch;
                audio.playbackRate = FolioVoices.rateFor(prefs.speed, style) * (1 + pitch);
                FolioVoices.applyEffect(audio, style?.effect ?? 'none', style?.volume ?? 1);
                audio.play().catch(e => { if (e.name !== 'AbortError') onError(); });
            });
        },
        prefetch(list, voice) { list.forEach(it => this.fetch(it, voice).catch(() => { })); },
        stop() { this.cancel?.(); },
        pause() { audio.pause(); },
        resume() { audio.play().catch(() => { }); return true; },
        setSpeed(s) { audio.playbackRate = FolioVoices.rateFor(s, styleOf(items[index])) * (1 + pitchOf(items[index])); },
    };

    const synth = window.speechSynthesis;
    const device = {
        voices: () => synth ? synth.getVoices() : [],
        speak(item, voiceUri, onProgress) {
            return new Promise((resolve, reject) => {
                if (!synth) { reject(new Error('This browser has no built-in voices.')); return; }
                // Some engines stop after about 15 seconds of one utterance, so speak short pieces.
                const parts = FolioSpeechText.split(spoken(item, false), 160).map(p => p.text);
                const style = styleOf(item);
                const voice = this.voices().find(v => v.voiceURI === voiceUri) ?? null;
                let i = 0, stopped = false;
                this.cancel = () => { stopped = true; synth.cancel(); resolve('stopped'); };
                const next = () => {
                    if (stopped) return;
                    if (i >= parts.length) { this.cancel = null; resolve('ended'); return; }
                    const u = new SpeechSynthesisUtterance(parts[i]);
                    if (voice) { u.voice = voice; u.lang = voice.lang; }
                    const pitch = pitchOf(item);
                    u.rate = Math.min(FolioVoices.rateFor(prefs.speed, style) * (1 + pitch), 3);
                    if (pitch) u.pitch = 1 + pitch * 4;
                    u.volume = Math.min(1, (style?.volume ?? 1) * FolioVoices.masterVolume());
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
    // The words sent to the voice: the book's pronunciation list applied (IPA only for server voices).
    const spoken = (item, serverVoice) => FolioVoices.pronounce(item.text, cast.pronounce, serverVoice);
    const voiceId = v => v?.slice(2) ?? null;

    // ---------- character voices ----------
    // Saved per book on the server: { enabled, dialogue, characters: { name: voice }, fixes: { quoteKey: name }, scan: { name: lines } }.
    // In fixes, '' means "read by the narrator" and '?' means "unknown speaker".
    let cast = { enabled: false, narrator: null, dialogue: null, characters: {}, fixes: {}, scan: {}, gender: {} };
    let castLoaded = null;
    let kokoroDown = false;        // the server voice failed: use the narrator's device voice for everyone
    function loadCast() {
        // Who says what is only worked out when character voices are on.
        castLoaded ??= FolioVoices.getCast(bookId)
            .then(c => Promise.all([c, FolioVoices.getAi(bookId).catch(() => null), c.enabled ? FolioVoices.getRules(bookId).catch(() => null) : undefined]))
            .then(([c, ai, rules]) => { cast = FolioVoices.attachAi(c, ai); if (rules !== undefined) FolioVoices.attachRules(cast, rules); resumeSpot = c.lastSpot ?? null; }).catch(() => { });
        return castLoaded;
    }
    // Where listening got to, so leaving the reader and coming back (on any device) picks up at the
    // same sentence and opens on its page.
    let resumeSpot = null;       // { location, quote } from the last visit
    function rememberSpot(item) {
        const location = item.startCfi ?? (item.page ? `page:${item.page}` : null);
        if (!location) return;
        FolioReader.remember?.(location);
        cast.lastSpot = { location, quote: item.text.slice(0, 80), at: new Date().toISOString() };
        saveCast();
    }
    function saveCast() { FolioVoices.saveCast(bookId, cast, () => FolioReader.toast("Character voices couldn't be saved.")); }
    const knownVoice = v => !!v && [...voiceSelect.options].some(o => o.value === v) && !(kokoroDown && v.startsWith('k:'));

    // Who says this passage: a name, '' for the narrator, or null when nobody knows.
    // Order: the reader's own fix, then the server's rules (they see the whole book: surnames, who's being
    // spoken to, two-person turns), then this page's simpler rules (offline), then the server AI's label for
    // lines the rules couldn't place. A small model is right most of the time, the rules more often.
    // The server's answer for a line: by its words when they have one answer in the whole book, else by its place.
    const ruleOf = item => item?.key == null ? null
        : cast._rules?.[item.key] ?? (item.contextKey != null ? cast._rulesContext?.[item.contextKey] : null) ?? null;
    function speakerOf(item) {
        if (item?.kind !== 'quote') return '';
        // Your fix for this very line (in its place) first, then one made before lines had places.
        const fix = item.key != null ? (item.contextKey != null ? cast.fixes[item.contextKey] : undefined) ?? cast.fixes[item.key] : undefined;
        if (fix !== undefined) return fix === '?' ? null : fix;
        // "Only when sure" (the default): a line nobody is sure about stays with the narrator instead of a guess.
        const sure = FolioVoices.sureOnly();
        const rule = ruleOf(item);
        if (rule?.[0] === '') return '';   // "I said" in a first-person book: the narrator's own line
        if (rule?.[0] && (!sure || rule[2] !== 'nearby')) return rule[0];
        if (item.speaker && item.via === 'tag') return item.speaker;
        if (item.speaker && !cast._rules && (!sure || item.via === 'beat')) return item.speaker;
        if (sure) return null;
        return (item.key != null ? cast._ai?.lines?.[item.key]?.[0] : null) ?? null;
    }
    // Italic/bold settings first; otherwise the mood the AI heard in a line.
    function styleOf(item) {
        const styled = FolioVoices.styleFor(item);
        if (styled) return styled;
        if (item?.kind !== 'quote' || item.key == null) return null;
        return FolioVoices.moodFor(cast._ai?.lines?.[item.key]?.[1] ?? ruleOf(item)?.[1]);
    }
    // The voice for a passage, with the styled-text blend for italics or bold.
    function voiceFor(item) {
        const base = speakerVoice(item);
        const style = styleOf(item);
        return style ? FolioVoices.mixVoice(base, style, knownVoice) : base;
    }
    function speakerVoice(item) {
        const mode = FolioVoices.modeOf(cast);
        if (mode === 'off' || item?.kind !== 'quote') return prefs.voice;
        const who = speakerOf(item);
        if (who === '') return prefs.voice;
        if (!who && FolioVoices.sureOnly()) return prefs.voice;
        const own = who ? cast.characters[who] : null;
        if (knownVoice(own)) return own;
        if (mode === 'narrator') {
            if (!who) return prefs.voice;
            const v = FolioVoices.narratorVariant(who, prefs.voice, voiceList, cast).voice;
            return v;   // built from the narrator and voices on the list, so always usable
        }
        const automatic = who ? autoVoice(who) : null;
        if (knownVoice(automatic)) return automatic;
        const dialogue = FolioVoices.dialogueFor(cast, voiceList);
        if (knownVoice(dialogue)) return dialogue;
        return prefs.voice;
    }
    // How much higher or lower a character's version of the narrator is (0 for everyone else).
    function pitchOf(item) {
        if (FolioVoices.modeOf(cast) !== 'narrator' || item?.kind !== 'quote') return 0;
        const who = speakerOf(item);
        if (!who || knownVoice(cast.characters[who])) return 0;
        return FolioVoices.narratorVariant(who, prefs.voice, voiceList, cast).pitch;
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

    let voiceList = [];            // every voice a reader can pick (FolioVoices.options)
    const bookLang = () => (adapter?.speech.language?.() || document.documentElement.lang || navigator.language || 'en').slice(0, 2).toLowerCase();
    async function fillVoices() {
        voiceList = await FolioVoices.options(bookLang());
        if (!voiceList.length) {
            voiceSelect.replaceChildren(Object.assign(document.createElement('option'), { textContent: 'No voices available' }));
            voiceSelect.disabled = true;
            return;
        }
        voiceSelect.disabled = false;
        // The narrator: this book's choice, else your default (saved to your account), else the server's.
        prefs.voice = FolioVoices.narratorFor(cast, voiceList, server.defaultVoice);
        FolioVoices.fillSelect(voiceSelect, voiceList, prefs.voice);
    }

    let voicesLoaded = null;
    function loadServerVoices() {
        voicesLoaded ??= fetchServerVoices();
        return voicesLoaded;
    }
    async function fetchServerVoices() {
        server = await FolioVoices.server();
        const d = await FolioVoices.getDefaults();
        if (d.speed) { prefs.speed = clampSpeed(d.speed); showSpeed(); audio.playbackRate = prefs.speed; }
        if (d.volume != null) { prefs.volume = Math.min(1, Math.max(0, Number(d.volume) || 0)); showVolume(); }
        await loadCast();
        await fillVoices();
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
    let peeked = null;             // the chapter whose following chapter has been looked into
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
            rememberSpot(item);
            caption.textContent = item.text;
            showSpeaker(item);
            const voice = voiceFor(item), engine = engineFor(voice);
            currentVoice = voice;
            prefetchAhead(items.slice(index + 1, index + 1 + PREFETCH));
            // Near the end of a chapter the next one's first lines are fetched too, so it starts without a wait.
            if (index + 1 + PREFETCH > items.length && peeked !== items && adapter.speech.peekNext) {
                peeked = items;
                adapter.speech.peekNext(MAX_LEN).then(next => { if (next && token === run) prefetchAhead(next.slice(0, PREFETCH)); }).catch(() => { });
            }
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
        // Back where listening stopped last time: carry on from that sentence, not the top of the page.
        const spot = resumeSpot;
        resumeSpot = null;
        if (spot?.location && isOnScreen(spot.location)) {
            const there = await ownMove(() => adapter.speech.at(spot.location, MAX_LEN, spot.quote));
            if (there.items.length) { items = there.items; index = there.index; return; }
        }
        const here = await adapter.speech.fromHere(MAX_LEN);
        items = here.items; index = here.index;
    }
    function isOnScreen(location) {
        if (location.startsWith('page:')) return adapter.speech.isVisible({ page: Number(location.slice(5)) });
        return adapter.speech.isVisible({ startCfi: location, endCfi: location });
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

    // Volume: 0 to 100%, saved with your defaults. Styled text and moods are louder or softer relative to it.
    const volumeBtn = $('listen-volume'), volumePop = $('volume-pop'), volumeRange = $('listen-volume-range');
    let unmuted = 1;
    function showVolume() {
        const v = prefs.volume ?? 1;
        volumeRange.value = String(v);
        $('listen-volume-label').textContent = `${Math.round(v * 100)}%`;
        volumeBtn.textContent = v === 0 ? '🔇' : v < 0.5 ? '🔉' : '🔊';
        volumeBtn.setAttribute('aria-label', `Volume ${Math.round(v * 100)}%`);
        $('listen-mute').textContent = v === 0 ? 'Unmute' : 'Mute';
    }
    let volumeRestart;
    async function setVolume(v) {
        prefs.volume = Math.min(1, Math.max(0, Math.round(Number(v) * 100) / 100));
        showVolume();
        savePrefs();
        await FolioVoices.setDefaults({ volume: prefs.volume });
        const style = styleOf(items[index]);
        FolioVoices.applyEffect(audio, style?.effect ?? 'none', style?.volume ?? 1);
        clearTimeout(volumeRestart);
        if (playing && engineFor(currentVoice ?? prefs.voice) === device) volumeRestart = setTimeout(restartCurrent, 350);
    }
    prefs.volume ??= 1;
    FolioVoices.getDefaults().then(d => { if (d.volume == null && prefs.volume !== 1) FolioVoices.setDefaults({ volume: prefs.volume }); });
    showVolume();
    volumeRange.addEventListener('input', () => setVolume(volumeRange.value));
    $('listen-mute').addEventListener('click', e => {
        e.stopPropagation();
        if (prefs.volume > 0) { unmuted = prefs.volume; setVolume(0); } else setVolume(unmuted || 1);
    });
    volumeBtn.addEventListener('click', e => {
        e.stopPropagation();
        volumePop.hidden = !volumePop.hidden;
        volumeBtn.setAttribute('aria-expanded', String(!volumePop.hidden));
        if (!volumePop.hidden) { speedPop.hidden = true; volumeRange.focus(); }
    });
    volumePop.addEventListener('click', e => e.stopPropagation());
    document.addEventListener('click', () => { if (!volumePop.hidden) { volumePop.hidden = true; volumeBtn.setAttribute('aria-expanded', 'false'); } });

    // Speed: 0.5× to 3× in 0.05× steps, with −/+ buttons and a slider.
    const speedRange = $('listen-speed-range'), speedPop = $('speed-pop');
    function clampSpeed(v) { const n = Math.round(Number(v) * 20) / 20; return Number.isFinite(n) ? Math.min(3, Math.max(0.5, n)) : 1; }
    function showSpeed() {
        const label = `${Number(prefs.speed.toFixed(2))}×`;
        speedSelect.textContent = label;
        speedSelect.setAttribute('aria-label', `Speed ${label}`);
        speedRange.value = String(prefs.speed);
        $('listen-slower').disabled = prefs.speed <= 0.5;
        $('listen-faster').disabled = prefs.speed >= 3;
    }
    let speedRestart;
    function setSpeed(v) {
        const next = clampSpeed(v);
        if (next === prefs.speed) { showSpeed(); return; }
        prefs.speed = next;
        showSpeed();
        savePrefs();
        FolioVoices.setDefaults({ speed: prefs.speed });
        kokoro.setSpeed(prefs.speed);
        // Device voices can't change speed mid-sentence: restart the passage once the slider settles.
        clearTimeout(speedRestart);
        if (engineFor(currentVoice ?? prefs.voice) === device) speedRestart = setTimeout(restartCurrent, 350);
    }
    prefs.speed = clampSpeed(prefs.speed);
    showSpeed();
    $('listen-slower').addEventListener('click', () => setSpeed(prefs.speed - 0.05));
    $('listen-faster').addEventListener('click', () => setSpeed(prefs.speed + 0.05));
    speedRange.addEventListener('input', () => setSpeed(speedRange.value));
    speedSelect.addEventListener('click', e => {
        e.stopPropagation();
        speedPop.hidden = !speedPop.hidden;
        speedSelect.setAttribute('aria-expanded', String(!speedPop.hidden));
        if (!speedPop.hidden) speedRange.focus();
    });
    speedPop.addEventListener('click', e => {
        e.stopPropagation();
        const b = e.target.closest('[data-speed]');
        if (b) setSpeed(b.dataset.speed);
    });
    document.addEventListener('click', () => { if (!speedPop.hidden) { speedPop.hidden = true; speedSelect.setAttribute('aria-expanded', 'false'); } });
    document.addEventListener('keydown', e => {
        if (bar.hidden || e.target.closest?.('input, textarea, select')) return;
        if (e.key === '[') setSpeed(prefs.speed - 0.05);
        else if (e.key === ']') setSpeed(prefs.speed + 0.05);
    });
    voiceSelect.addEventListener('change', () => {
        prefs.voice = voiceSelect.value;
        kokoroDown = false;
        cast.narrator = prefs.voice;
        saveCast();
        if (!FolioVoices.defaults().voice) FolioVoices.setDefaults({ voice: prefs.voice });
        savePrefs();
        if (castBody && !castBody.closest('.panel').hidden) renderCast();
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
        resumeSpot = null;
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
        if (FolioVoices.modeOf(cast) === 'off' || item?.kind !== 'quote') { chip.hidden = true; return; }
        const who = speakerOf(item);
        chip.hidden = false;
        chip.textContent = who === '' ? 'Narrator' : who ?? 'Unknown speaker';
        chip.classList.toggle('unknown', who == null);
    }
    function hideSpeakerMenu() { if (menu) menu.hidden = true; }
    function fixSpeaker(item, who) {
        if (!item?.key) return;
        cast.fixes[item.contextKey ?? item.key] = who;
        if (who && who !== '?') cast.scan[who] ??= 1;
        saveCast();
        hideSpeakerMenu();
        showSpeaker(item);
        renderCast();
        FolioReader.toast(who === '' ? 'This line is read by the narrator now.' : who === '?' ? 'This line uses the dialogue voice now.' : `Got it: ${who} says this.`);
        if (playing && items[index] === item) restartCurrent();
        // Your correction is a fact the server places the lines around it by: in a back-and-forth, fixing one line
        // puts the rest of the exchange right. Only that chapter is worked out again, and only lines whose voice
        // changed get new sound.
        if (cast.enabled !== false) FolioVoices.getRules(bookId, cast.fixes).then(found => {
            if (!found) return;
            FolioVoices.attachRules(cast, found);
            if (chipItem) showSpeaker(chipItem);
            if (playing) prefetchAhead(items.slice(index + 1, index + 1 + PREFETCH));
        }).catch(() => { });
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

    function autoVoice(name) {
        return FolioVoices.autoVoices(cast, voiceList, prefs.voice, bookLang(), kokoroDown).voiceFor(name);
    }
    const ranked = () => FolioVoices.ranked(cast);
    let editorHandle = null;
    function renderCast() {
        if (!castBody) return;
        editorHandle = FolioVoices.editor(castBody, {
            cast, bookId, list: voiceList, serverDefault: server.defaultVoice, lang: bookLang(),
            save: saveCast, toast: FolioReader.toast,
            spot: () => adapter?.recapSpot?.(),
            scan: adapter?.speech.scanSpeakers ? f => adapter.speech.scanSpeakers(f) : null,
            changed(what) {
                if (what === 'narrator' || what === 'default') {
                    prefs.voice = FolioVoices.narratorFor(cast, voiceList, server.defaultVoice);
                    voiceSelect.value = prefs.voice;
                }
                showSpeaker(items[index]);
                if (playing) restartCurrent();
            },
        });
    }
    $('listen-cast')?.addEventListener('click', async () => {
        await loadServerVoices();
        renderCast();
    });

    // Used by the readers (tap to listen) and by tests.
    window.folioListen = { isOpen: () => !bar.hidden, startAt, state: () => ({ playing, index, count: items.length, voice: prefs.voice, currentVoice, loading: playBtn.classList.contains('loading'), kind: items[index]?.kind ?? null, style: items[index]?.style ?? null, speaker: items[index] ? speakerOf(items[index]) : null, cast, rate: audio.playbackRate, volume: audio.volume, item: items[index]?.text ?? null }) };
})();
