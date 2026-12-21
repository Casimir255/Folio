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

    // ---------- the bar ----------
    const playBtn = $('listen-play'), caption = $('listen-caption'), status = $('listen-status');
    const voiceSelect = $('listen-voice'), speedSelect = $('listen-speed'), sleepSelect = $('listen-sleep');

    function setStatus(text) { status.textContent = text ?? ''; status.hidden = !text; }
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
            const voice = prefs.voice, engine = engineFor(voice);
            engine.prefetch(items.slice(index + 1, index + 1 + PREFETCH), voiceId(voice));
            setStatus(engine === kokoro && !kokoro.isReady(item, voiceId(voice)) ? 'Preparing voice…' : null);
            try {
                const result = await engine.speak(item, voiceId(voice), f => {
                    if (token !== run) return;
                    setStatus(null);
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
                    const local = [...voiceSelect.options].find(o => o.value.startsWith('d:'));
                    if (local) { prefs.voice = local.value; voiceSelect.value = local.value; }
                    continue;
                }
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
        const engine = engineFor(prefs.voice);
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
        setMedia();
        if (!items.length || !items[index] || !adapter.speech.isVisible(items[index])) await startFromPage();
        if (!items.length) {
            // Nothing on this page (an image, say): move on to the next section.
            items = []; index = 0;
        }
        loop(run);
    }

    function pause(message) {
        playing = false;
        if (engineFor(prefs.voice) === kokoro && !audio.paused && kokoro.cancel) { kokoro.pause(); pausedIndex = index; }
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
        else { ownMove(() => adapter.speech.show(items[index])); caption.textContent = items[index].text; }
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
        // The reading area changed size; let the book re-lay itself out.
        window.dispatchEvent(new Event('resize'));
    }
    function closeBar() {
        pause();
        stopSound();
        adapter?.speech.clear();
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
        if (engineFor(prefs.voice).setSpeed(prefs.speed) === 'restart') restartCurrent();
    });
    voiceSelect.addEventListener('change', () => {
        prefs.voice = voiceSelect.value;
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
        setMedia();
        const here = await ownMove(() => adapter.speech.at(target.location, MAX_LEN, target.quote));
        items = here.items; index = here.index;
        loop(run);
    }

    // Used by the readers (tap to listen) and by tests.
    window.folioListen = { isOpen: () => !bar.hidden, startAt, state: () => ({ playing, index, count: items.length, voice: prefs.voice, rate: audio.playbackRate, item: items[index]?.text ?? null }) };
})();
