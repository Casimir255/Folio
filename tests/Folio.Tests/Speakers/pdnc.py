#!/usr/bin/env python3
"""Turns novels from the Project Dialogism Novel Corpus (PDNC, CC-BY 4.0) into the small files the speaker
scoring reads: text.txt, quotes.tsv (start, end, speaker, kind) and people.tsv (name, gender, other names).

    python3 pdnc.py <pdnc>/data <out> [--chars 60000] [Book ...]

--chars keeps the opening chapters only (cut at the first chapter heading past that many characters).
"""
import ast, csv, os, re, sys

csv.field_size_limit(10**9)
HEADING = re.compile(r'^[ \t]*(?:CHAPTER|Chapter|BOOK|PART)\b.*$', re.M)
SAYS_I = re.compile(r'\bI\b')


def cut_at(text, chars):
    if not chars or len(text) <= chars: return len(text)
    heading = HEADING.search(text, chars)
    if heading: return heading.start()
    blank = text.find('\n\n', chars)
    return len(text) if blank < 0 else blank


def convert(src, out, chars):
    text = open(os.path.join(src, 'novel_text.txt'), encoding='utf-8').read()
    end = cut_at(text, chars)
    people = list(csv.DictReader(open(os.path.join(src, 'character_info.csv'), encoding='utf-8')))
    quotes, narrator = [], {}
    for row in csv.DictReader(open(os.path.join(src, 'quotation_info.csv'), encoding='utf-8')):
        speaker, kind = row['speaker'].strip(), row['quoteType'].strip()
        if not speaker or kind in ('', 'nan'): continue
        if SAYS_I.search(row['referringExpression'] or ''): narrator[speaker] = narrator.get(speaker, 0) + 1
        for start, stop in ast.literal_eval(row['quoteByteSpans']):
            if stop <= end: quotes.append((start, stop, speaker, kind))
    os.makedirs(out, exist_ok=True)
    with open(os.path.join(out, 'text.txt'), 'w', encoding='utf-8', newline='\n') as f: f.write(text[:end])
    with open(os.path.join(out, 'quotes.tsv'), 'w', encoding='utf-8', newline='\n') as f:
        for q in sorted(quotes): f.write('\t'.join(map(str, q)) + '\n')
    with open(os.path.join(out, 'people.tsv'), 'w', encoding='utf-8', newline='\n') as f:
        for p in people:
            names = sorted(set(ast.literal_eval(p['Aliases'])) - {p['Main Name']})
            f.write('\t'.join([p['Main Name'], p['Gender'], '|'.join(names)]) + '\n')
    # A first-person book: whoever the "I said" lines belong to.
    top = max(narrator.items(), key=lambda kv: kv[1], default=(None, 0))
    return top[0] if top[1] >= 10 and top[1] > sum(narrator.values()) * 0.6 else ''


def main(argv):
    chars, args = 0, []
    it = iter(argv)
    for a in it:
        if a == '--chars': chars = int(next(it))
        else: args.append(a)
    src, out, books = args[0], args[1], args[2:] or sorted(os.listdir(args[0]))
    os.makedirs(out, exist_ok=True)
    with open(os.path.join(out, 'books.tsv'), 'w', encoding='utf-8', newline='\n') as f:
        for book in books:
            f.write(f'{book}\t{convert(os.path.join(src, book), os.path.join(out, book), chars)}\n')


if __name__ == '__main__': main(sys.argv[1:])
