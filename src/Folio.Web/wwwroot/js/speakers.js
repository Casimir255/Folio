// Who is speaking? Splits text into narration and quoted dialogue, then guesses the speaker of each
// quote from speech tags ("said Harry", "Hermione asked"), action beats ("Ron frowned. 'No.'") and
// the back-and-forth of a two-person conversation. Rule-based and deliberately cautious: when it
// can't tell, the speaker stays unknown and the reader's "dialogue voice" is used.
//
// The server has a fuller set of rules (SpeechRules.cs) that the reader uses for EPUBs when it can.
// This file is still needed: it splits every paragraph into narration and quotes for the reader,
// it is the only speaker guess for PDFs, and it is the fallback when the server's answer is not
// there (an offline book). New speaker rules belong on the server, not here.
window.FolioSpeakers = (() => {
    const VERBS = [
        'said', 'says', 'say', 'asked', 'asks', 'replied', 'replies', 'answered', 'answers', 'shouted', 'shouts', 'whispered',
        'whispers', 'cried', 'cries', 'called', 'calls', 'muttered', 'mutters', 'murmured', 'murmurs', 'yelled', 'yells',
        'added', 'adds', 'continued', 'continues', 'began', 'begins', 'exclaimed', 'exclaims', 'snapped', 'snaps', 'growled',
        'growls', 'sighed', 'sighs', 'laughed', 'laughs', 'told', 'tells', 'demanded', 'demands', 'insisted', 'insists',
        'warned', 'warns', 'hissed', 'hisses', 'breathed', 'screamed', 'screams', 'roared', 'roars', 'offered', 'offers',
        'admitted', 'admits', 'agreed', 'agrees', 'explained', 'explains', 'repeated', 'repeats', 'suggested', 'suggests',
        'wondered', 'wonders', 'mumbled', 'mumbles', 'protested', 'protests', 'interrupted', 'interrupts', 'gasped', 'gasps',
        'sobbed', 'sobs', 'pleaded', 'pleads', 'urged', 'urges', 'announced', 'announces', 'declared', 'declares', 'grumbled',
        'grumbles', 'groaned', 'groans', 'chuckled', 'chuckles', 'shrieked', 'shrieks', 'bellowed', 'bellows', 'stammered',
        'stammers', 'stuttered', 'stutters', 'retorted', 'retorts', 'responded', 'responds', 'remarked', 'remarks', 'observed',
        'noted', 'notes', 'grunted', 'grunts', 'whimpered', 'barked', 'barks', 'spat', 'drawled', 'drawls', 'sneered', 'sneers',
        'joked', 'jokes', 'teased', 'teases', 'called out', 'went on', 'piped up', 'spoke', 'speaks', 'confirmed', 'corrected',
        'promised', 'reminded', 'ordered', 'commanded', 'begged', 'whined', 'conceded', 'murmured softly', 'asked quietly',
        'inquired', 'inquires', 'enquired', 'enquires', 'queried', 'questioned', 'reasoned', 'countered', 'objected', 'mused', 'ventured', 'prompted', 'pressed', 'persisted', 'interjected', 'chimed in', 'cut in', 'argued', 'boomed', 'croaked', 'rasped', 'purred', 'cooed', 'lamented', 'moaned', 'wailed', 'howled', 'sang', 'chanted', 'recalled', 'confessed', 'assured', 'accused', 'scolded', 'snorted', 'scoffed', 'huffed', 'panted', 'mouthed', 'uttered', 'proclaimed', 'stated', 'informed', 'instructed', 'advised', 'cautioned', 'assented', 'concluded', 'greeted', 'hollered', 'thundered', 'quipped', 'wheezed', 'blurted', 'blurted out', 'answered back', 'shouted back', 'called back', 'asserted', 'maintained', 'rejoined', 'returned', 'pointed out',
    ];
    const verbRe = VERBS.slice().sort((a, b) => b.length - a.length).map(v => v.replace(' ', '\\s+')).join('|');
    // A name: one to three capitalised words, allowing titles like "Mr." and "Professor".
    const NAME = "((?:(?:Mr|Mrs|Ms|Miss|Dr|Prof|Professor|Sir|Lady|Lord|Madam|Madame|Captain|Uncle|Aunt|King|Queen|Prince|Princess|Father|Mother|Master)\\.?\\s+)?[A-Z][\\p{L}'’-]+(?:\\s+[A-Z][\\p{L}'’-]+){0,2})";
    const NOT_NAMES = new Set(['He', 'She', 'They', 'I', 'We', 'You', 'It', 'The', 'A', 'An', 'But', 'And', 'Then', 'So', 'Or',
        'His', 'Her', 'Their', 'My', 'Our', 'Your', 'This', 'That', 'There', 'Here', 'What', 'When', 'Where', 'Why', 'How', 'Who',
        'Yes', 'No', 'Oh', 'Well', 'Now', 'Still', 'Just', 'Even', 'If', 'As', 'At', 'In', 'On', 'Of', 'For', 'With', 'After',
        'Before', 'Someone', 'Somebody', 'Everyone', 'Nobody', 'One', 'Another', 'Mum', 'Mom', 'Dad', 'Sir', 'Madam', 'God',
        'Chapter', 'Part', 'Book', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday', 'Sunday', 'Mr', 'Mrs']);
    const PRONOUNS = /^(he|she|they|i|we)$/i;

    const tagAfter = new RegExp(`^[\\s,;:—–-]*(?:${verbRe})\\s+${NAME}`, 'u');           // “…,” said Harry
    const tagAfterName = new RegExp(`^[\\s,;:—–-]*${NAME}\\s+(?:\\p{L}+ly\\s+)?(?:${verbRe})\\b`, 'u'); // “…,” Harry said
    const tagAfterPronoun = new RegExp(`^[\\s,;:—–-]*(?:(he|she|they|i)\\s+(?:\\p{L}+ly\\s+)?(?:${verbRe})|(?:${verbRe})\\s+(he|she|they))\\b`, 'iu');
    const tagBefore = new RegExp(`${NAME}\\s+(?:\\p{L}+ly\\s+)?(?:${verbRe})(?:\\s+\\p{L}+){0,4}[\\s,:—–-]*$`, 'u'); // Harry said, “…”
    const beatName = new RegExp(`^\\s*${NAME}\\s+\\p{Ll}`, 'u');                            // Ron frowned. “…”

    const OPEN = { '“': '”', '"': '"', '«': '»', '„': '“', '‘': '’' };

    // Narration and quote runs, as offsets into text.
    function segment(text) {
        const out = [];
        let i = 0, last = 0;
        while (i < text.length) {
            const ch = text[i];
            const close = OPEN[ch];
            // A single quote only opens dialogue at the start of a word (not an apostrophe).
            const opens = close && (ch !== '‘' || i === 0 || /[\s(—–-]/.test(text[i - 1]));
            if (!opens) { i++; continue; }
            let j = i + 1;
            for (; j < text.length; j++) {
                if (text[j] !== close) continue;
                if (close === '’' && /\p{L}/u.test(text[j + 1] ?? '')) continue; // don’t, it’s
                break;
            }
            // An unclosed quote runs to the end of the paragraph (multi-paragraph speech).
            const end = Math.min(text.length, j + 1);
            if (i > last) out.push({ start: last, end: i, kind: 'narration' });
            out.push({ start: i, end, kind: 'quote' });
            last = i = end;
        }
        if (last < text.length) out.push({ start: last, end: text.length, kind: 'narration' });
        return out.filter(s => /[\p{L}\p{N}]/u.test(text.slice(s.start, s.end)));
    }

    function cleanName(n) {
        if (!n) return null;
        n = n.replace(/['’]s$/, '').replace(/\s+/g, ' ').trim();
        const first = n.split(' ')[0].replace(/\.$/, '');
        if (NOT_NAMES.has(n) || (NOT_NAMES.has(first) && !/^(Mr|Mrs|Ms|Miss|Dr|Sir|Lady|Lord|Madam)$/.test(first))) return null;
        if (n.length < 2 || n.length > 40) return null;
        return n;
    }

    // Speakers for every quote in a run of paragraphs (one section of a book).
    // paragraphs: [{ text, segments }] → sets segment.speaker (string or null) and segment.key.
    function attribute(paragraphs) {
        const recent = [];  // speakers of the last few quoted paragraphs, newest first
        for (const p of paragraphs) {
            const quotes = p.segments.filter(s => s.kind === 'quote');
            if (!quotes.length) { if (p.text.trim().length > 200) recent.length = 0; continue; } // long narration ends a conversation
            let paraSpeaker = null, via = 'paragraph';
            for (let qi = 0; qi < p.segments.length; qi++) {
                const s = p.segments[qi];
                if (s.kind !== 'quote') continue;
                s.key = quoteKey(p.text.slice(s.start, s.end));
                const after = p.segments[qi + 1]?.kind === 'narration' ? p.text.slice(p.segments[qi + 1].start, p.segments[qi + 1].end) : '';
                const before = p.segments[qi - 1]?.kind === 'narration' ? p.text.slice(p.segments[qi - 1].start, p.segments[qi - 1].end) : '';
                let who = null, m;
                if ((m = tagAfter.exec(after))) who = cleanName(m[1]);
                if (!who && (m = tagAfterName.exec(after))) who = cleanName(m[1]);
                if (!who && (m = tagBefore.exec(before))) who = cleanName(m[1]);
                // "he said": the same person as earlier in this paragraph, if any.
                const pm = !who && tagAfterPronoun.exec(after);
                if (pm) { who = paraSpeaker; if (who) s.pronoun = (pm[1] || pm[2]).toLowerCase(); }
                else if (who && m) {
                    // "said Harry, his voice low": a hint at who they are.
                    const rest = after.slice(m.index + m[0].length, m.index + m[0].length + 40);
                    const g = /^[\s,;]+(?:and\s+)?(his|her|he|she)\b/i.exec(rest);
                    if (g) s.pronoun = g[1].toLowerCase();
                }
                s.speaker = who;
                if (who) { paraSpeaker = who; s.via = 'tag'; }
            }
            // Untagged quotes in a paragraph with a known speaker are theirs too
            // (a paragraph is one person talking, by convention).
            if (!paraSpeaker) {
                const firstNarr = p.segments[0]?.kind === 'narration' ? p.text.slice(p.segments[0].start, p.segments[0].end) : '';
                const m = beatName.exec(firstNarr);
                if (m) { paraSpeaker = cleanName(m[1]); via = 'beat'; }
            }
            if (!paraSpeaker && p.segments.every(s => s.kind === 'quote') && recent.length >= 2 && recent[0] && recent[1] && recent[0] !== recent[1]) {
                // A bare line in a two-person exchange: the other one speaks.
                paraSpeaker = recent[1];
                via = 'turns';
            }
            for (const s of quotes) if (!s.speaker && paraSpeaker) { s.speaker = paraSpeaker; s.via = via; }
            recent.unshift(paraSpeaker);
            recent.length = Math.min(recent.length, 3);
        }
        return paragraphs;
    }

    // A stable id for a quote, so a fix made by the reader survives re-opening the book.
    function quoteKey(text) {
        const t = text.toLowerCase().replace(/[^\p{L}\p{N}]+/gu, ' ').trim().slice(0, 120);
        let h = 2166136261;
        for (let i = 0; i < t.length; i++) { h ^= t.charCodeAt(i); h = Math.imul(h, 16777619); }
        return (h >>> 0).toString(36) + '.' + t.length;
    }

    // Count speakers over many paragraphs: Map name -> { lines, tagged }. Only names seen in a real
    // speech tag ("said Ron") at least once are trusted as characters.
    function tally(paragraphs, into = new Map()) {
        for (const p of paragraphs) for (const s of p.segments) {
            if (s.kind !== 'quote' || !s.speaker) continue;
            const t = into.get(s.speaker) ?? { lines: 0, tagged: 0, he: 0, she: 0 };
            t.lines++;
            if (s.via === 'tag') t.tagged++;
            if (s.pronoun === 'he' || s.pronoun === 'his') t.he++;
            if (s.pronoun === 'she' || s.pronoun === 'her') t.she++;
            into.set(s.speaker, t);
        }
        return into;
    }

    // 'm', 'f' or null: from a title ("Mrs. Weasley") or from the pronouns in their speech tags.
    const MALE = /^(Mr|Sir|Lord|King|Prince|Father|Uncle|Master|Brother)\b/, FEMALE = /^(Mrs|Ms|Miss|Lady|Madam|Madame|Queen|Princess|Mother|Aunt|Sister)\b/;
    function gender(name, t) {
        if (MALE.test(name)) return 'm';
        if (FEMALE.test(name)) return 'f';
        if (t && t.he >= 1 && t.he >= 2 * t.she) return 'm';
        if (t && t.she >= 1 && t.she >= 2 * t.he) return 'f';
        return null;
    }

    // A small stable number for a name, so automatic voices don't change between visits.
    function hash(text) {
        let h = 2166136261;
        for (let i = 0; i < text.length; i++) { h ^= text.charCodeAt(i); h = Math.imul(h, 16777619); }
        return h >>> 0;
    }

    // Paragraph text of a chapter that isn't on screen (no layout, so go by element names).
    function rawParagraphs(doc) {
        const sel = 'p, div, li, blockquote, dd, dt, h1, h2, h3, h4, h5, h6, td, th, figcaption, pre';
        const out = [];
        for (const el of doc.querySelectorAll(sel)) {
            if (el.querySelector(sel)) continue; // only the innermost blocks
            const text = el.textContent;
            if (/[\p{L}\p{N}]/u.test(text)) out.push({ text, segments: segment(text) });
        }
        return out;
    }

    // Every speaker in an epub.js book, with how many lines they have: Map name -> tally.
    async function scanEpub(book, onProgress) {
        const result = new Map();
        const items = book.spine.spineItems ?? [];
        for (let i = 0; i < items.length; i++) {
            const section = items[i];
            try {
                const doc = await section.load(book.load.bind(book));
                tally(attribute(rawParagraphs(doc.ownerDocument ?? doc)), result);
            } catch (e) { console.warn('Could not scan a chapter', e); }
            finally { try { section.unload(); } catch { } }
            onProgress?.((i + 1) / items.length);
        }
        return result;
    }

    return { segment, attribute, quoteKey, tally, gender, hash, rawParagraphs, scanEpub, isPronoun: w => PRONOUNS.test(w) };
})();
