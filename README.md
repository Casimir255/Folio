# Folio

A self-hosted ebook library and reader, written in C# (ASP.NET Core, .NET 10).

Upload your EPUBs, browse them as a cover grid, and read them in the browser. Your place in each book is saved on the server, so you can pick up on any device.

## What works today

- **Bookshelves.** Make your own shelves (Favorites, Sci-fi, Book club…) and see them as real wooden bookcases with book spines. Spine colours come from each cover, thickness from the page count. Pick the wood (oak, walnut, cherry, maple, white, black), switch between spines and face-out covers, drag books between shelves to add them, drag within a shelf to arrange them, and drag shelves to reorder them. Automatic shelves show what you're reading, what you've finished, and what isn't shelved yet.
- **Smart shelves.** A shelf can fill itself from rules: tag, author, series, title, reading status, rating, when it was added, year, length, format, owner, or a subject in your own words ("life at sea"), matching all or any of them. The editor shows the books that fit while you type, and a brass plate on the bookcase says what the shelf holds. Take a book off and it stays off; drag one on and it stays on. Subjects are matched by meaning with the small local search model, so they need AI turned on; every other rule works without it.
- **Tag suggestions (local AI).** On a book's page and at Library → ⋯ → Tag suggestions, Folio suggests tags from what your books are about: your own tags, learned from the books you gave them (three or more), and common genres. Nothing is tagged until you accept it, and a no is remembered for that book.
- **Home page.** Opens with rows of covers: what you are reading, the next book in each series you follow, recent additions, unread books like one you loved, and a daily pick of forgotten ones. "Change rows" hides, orders and adds rows; any of your shelves can be one. "Because you liked…" uses the local search model when AI is on, and shared authors and tags when it isn't.
- **Library.** Cover grid or bookcase view, sort by recently added, recently read, title, author (by last name), series, progress or rating, and filter by reading status, tag or text.
- **Series and authors.** Library → Series shows every series with how far you are; a series page has its books in order, what to read next, and dashed covers for the numbers you don't have. "Look for missing books" asks Open Library (only when you press it) for the titles, later books included. Library → Authors groups everything by author. Series come from the book's file or from what you type under Edit details.
- **Book details.** Edit title, authors, series and number, year, publisher, ISBN, language and description. Star ratings, tags, shelf membership, custom cover upload, and **Find details online** (Open Library) to fill in missing info and covers.
- **Formats.** EPUB, PDF, CBZ comics, and Kindle books without copy protection (MOBI, AZW, AZW3). PDFs get a cover drawn from page 1; comics read their ComicInfo.xml (title, series, number, writer).
- **Reader.** EPUB: pages or scroll, light/sepia/dark, text size, line spacing, fonts, table of contents. PDF: fit page or width, zoom, outline, dark mode. Comics: fit height or width, one or two pages, manga (right-to-left) mode.
- **Reading your way.** Black and custom colours, side margins, alignment (with hyphenation), paragraph and letter spacing, one or two pages on wide screens, and your own fonts (TTF, OTF, WOFF, WOFF2). Tap the page to turn it (both sides, or one-handed), tap the middle to hide the bars, and use a reading ruler that dims everything but a few lines. Save a look as a preset; presets and fonts are kept in your account, and a new device starts with the look you used last.
- **Highlights, notes and bookmarks.** Select text for five highlight colours or a note, tap a highlight to change or delete it, bookmark any page, see them all in the reader or on the Notes page, and export as Markdown per book or all at once.
- **Dictionary.** Double-click a word (or select it and tap Define) for its definition, from the Free Dictionary API.
- **Full-text search.** Search the text of every EPUB and PDF in your library, or inside the book you're reading. Results jump to the passage.
- **Listen mode.** Tap 🎧 in the reader and Folio reads the book aloud from the page you're on. The passage being read is highlighted and the pages turn by themselves; turn a page yourself and the voice follows. Play, pause, skip back or forward a passage, speed from 0.5× to 3× in 0.05× steps (−/+, a slider, or `[` `]`; pitch stays natural), volume (🔊, saved to your account), a sleep timer, and lock-screen controls on phones. Two kinds of voices:
  - **Kokoro (server):** natural AI voices from a self-hosted [Kokoro-FastAPI](https://github.com/remsky/Kokoro-FastAPI) server (included in docker-compose.yml). Folio prepares the next few passages ahead and saves the audio, so each passage is only made once. Near the end of a chapter the first passages of the next one are made too, so a new chapter starts without a wait.
  - **This device:** the voices built into the phone, tablet or computer. No server needed, and it works offline. If Kokoro stops answering, Folio switches to a device voice so the reading carries on.
  Works for EPUB and PDF (comics have no text to read). A spinner on the play button shows while the first audio is on its way.
- **Character voices.** Tap 🎭 in the listen bar to give each character their own voice. Folio splits the text into narration and dialogue and works out who's speaking from speech tags ("said Anna", "Tom asked", "Martha sighed. “…”") and the back-and-forth of a two-person conversation. "Find characters" reads the whole book and lists everyone who speaks, busiest first (top 10, then Show all and search). Each character gets an automatic voice picked from their name, so it stays the same every time, matched to he/she when titles or pronouns make it clear; minor characters share a few background voices, and unknown speakers use the "Unknown speakers" voice (or the narrator). Pick any voice to override. While listening, the speaker's name shows above the text: tap it to say who really said a line, and Folio remembers. A correction is a fact for the lines around it too: in a back-and-forth with no names in it, putting one line right puts the turns after it right. Only that chapter is worked out again, and only lines whose voice changed get new audio. Settings are saved per book and per reader.
- **Who is speaking, with a confidence.** For every line of speech the server weighs the clues around it together (name tags, "he said", who was spoken to, who acts beside the line, the back-and-forth of the conversation, who is in the scene) and works out how likely each character is. A line only gets a character's voice when that is at least 85% sure; anything less stays with the narrator, because a wrong voice is worse than the narrator's. The weights are learned from novels in which every speaker was marked by hand, and a test scores the result on them: about half of all lines get a character's voice, and 96% of those are the right one. See [tests/Folio.Tests/Speakers](tests/Folio.Tests/Speakers/README.md).
- **Voice settings that follow you.** Each book remembers its own narrator and character voices. Your defaults (narrator, speed, unknown-speaker voice, character voices on or off) are saved to your account, so they come back on any device and after signing out. The book's page has the same voice settings as the reader, so you can set a book up before you open it. Admins can turn Kokoro voices off (Server admin → Narration → Voices readers can use); hidden voices disappear from every menu and from automatic character voices.
- **Styled text and pronunciations.** In 🎭 → *Styled text*, long italic or bold passages (thoughts, letters, signs) can be read their own way: blend in another Kokoro voice (e.g. 30% of a second voice), change the speed and volume, and add a light effect (small room, far away, soft, phone/radio). A single emphasised word stays with its sentence. *Pronunciations* fixes names per book: type a respelling ("Her-my-oh-nee") or IPA between slashes (`/hɜːˈmaɪəni/`, server voices only, sent to Kokoro as `[Hermione](/hɜːˈmaɪəni/)`). Every voice has a ▶ button to hear a sample.
- **Prepare this book (local AI).** With AI on (Server admin → AI), 🎭 → *Prepare this book* gets an EPUB ready in one background job with one progress bar: the names in it, what the main characters sound like ("old, gravelly"), which unusual names need a respelling, and the summary and glossary of every chapter that the recap, *Story so far* and *Who's this?* use. It starts with the chapter you are in and works round the book from there, loads the model once, reads each chapter once for its summary and its glossary together, and saves as it goes, so it carries on where it stopped after a restart or after a reader needed the model in between. An admin can have every new book prepared as it is added. Character descriptions steer automatic voices towards a fitting Kokoro voice; name suggestions appear under *Pronunciations* to listen to and add. Results are shared by everyone who reads the book. On a 4-core CPU with no GPU the first seven chapters of *Alice's Adventures in Wonderland* (about 15,000 words) take 9 to 10 minutes to prepare; as separate jobs the same work took 22 minutes. The step-by-step timings are in [tests/Folio.Tests/Speakers](tests/Folio.Tests/Speakers/README.md).
- **AI picks for unsure speakers (local, off unless you turn it on).** An admin can also let the model help decide who is speaking (Server admin → AI → *Let the AI help decide who is speaking*). The clues in the text still come first. For a line they leave unsure, the model reads the scene and picks between the few people it could be; its pick counts as one more clue, the line gets a character's voice only when the clues and the model together are sure, and where the text hints at a mood ("she whispered", "!") the model says how the line is said. Only a model that was scored on marked-up books is asked: Qwen3.5 2B, the default. It is off to begin with because it did not hold up: over two samples of unsure lines from the marked-up novels it gave about 1 line in 7 a voice, and 83% of those were right (95% on the first sample, 68% on the second), against 96% for the clues alone. A wrong voice is worse than the narrator's. It is part of *Prepare this book* when it is on, the model is only asked where an answer could settle a line, and on a 4-core CPU each question takes 2 to 3 seconds (the seven chapters above then take about 14 minutes, where they took 33). The numbers are in [tests/Folio.Tests/Speakers](tests/Folio.Tests/Speakers/README.md).
- **Story so far, glossary and "Who's this?" (local AI, spoiler-free).** 📜 in the reader shows a timeline of the chapters before the one you're in (the same chapter summaries "Previously on…" uses) and a glossary of people, places, groups, things and terms, built chapter by chapter in the background. Select a name and tap *Who's this?* for a two-or-three sentence reminder written only from what you've read up to your page. Nothing from later in the book is sent to the model.
- **Background jobs.** New books are indexed for search in the background, so uploads are quick. Jobs are saved in the database and pick up where they left off after a restart. Admins get a jobs page (Server admin → Background jobs & AI) with progress, pause/resume, cancel and run again.
- **"Previously on…" (local AI).** Tap ↺ in the reader for a short recap of the story up to where you are, and never past it. Coming back to a book after a few days, Folio offers one. The AI runs inside Folio itself with [LLamaSharp](https://github.com/SciSharp/LLamaSharp) (llama.cpp): no separate app, nothing sent to the cloud. An admin turns it on and Folio downloads a small GGUF model once (Qwen3.5 2B by default, Apache 2.0, about 1.3 GB; any GGUF that llama.cpp has a chat template for works for recaps). It runs on the CPU; GPU layers can be set for a GPU build. Chapter summaries are made once per book in the background (for books people are reading, or every book if you choose) and saved. A recap is then two short pieces written side by side: the story so far, from the saved summaries, and what has just happened, from the chapter you are in up to your place (about 35 seconds on a 4-core CPU, half what it took in two passes); a reader waiting on a recap always goes ahead of background work.
- **Reading progress.** Saved to the server as you read and restored on any device.
- **Shelf decor and Shelf shuffle.** Each shelf can wear decorations: holiday lights, snow, flowers, plants, autumn pumpkins, candles, or "Seasonal", which changes with the month. Shelf shuffle (on the Shelves page, each shelf, and the library ⋯ menu) runs a light along your shelves and picks a random unread book.
- **Reading stats and goals.** From Folio's own data only: time with a book open (counted while you're active), page turns, books finished, a yearly goal with an on-pace marker, current and best streaks, minutes per day for the last 30 days, a calendar of the whole year, and most-read authors and tags.
- **Accounts and admin.** The first account becomes the admin. The admin page adds people, resets passwords (gives a temporary one), makes or removes admins, locks or deletes accounts, and opens or closes sign-up. With sign-up closed, an invite link lets one person in. Books can have a storage limit, for everyone or per person, and two-factor sign-in can be required for admins. Each person has their own library, shelves, notes and progress.
- **Family sharing.** Share any of your books with everyone on the server. They can read it and keep their own place, notes and shelves; only you can edit or remove it. The library can show everyone's books, only yours, or only shared ones.
- **Two-factor sign-in and password reset.** Authenticator-app codes with a QR code, recovery codes, and password-reset emails when SMTP is configured.
- **Library folders.** Server admin → Library folders points Folio at folders of books already on the server. The books are read where they are: Folio never copies, moves, changes or deletes the files. New files show up on their own, moved and renamed files keep their notes, and a missing file or unplugged disk never removes a book. Folders made by Calibre bring the titles, series, tags and covers you see there (read when a book is added). Removing a book in Folio leaves its file alone and doesn't add it back.
- **Backups and export.** Automatic daily database backups (keeps 14), "Back up now", and a one-click full backup zip with the database, every uploaded book and every cover (books in library folders stay in their folders, so back those up yourself). Anyone can export their own library as a zip (books named "Author - Title", covers, library.json, notes in Markdown).
- **Settings without the config file.** Server admin → Settings changes backups, the upload limit, space for narration audio, how many passages are voiced at once, and the mail server (with a test email). Changes apply right away and win over the config file.
- **AI on your terms.** Server admin → Jobs & AI has a switch for each AI feature, hours when long AI jobs may run, a pause while someone listens with a Kokoro voice, and how sure Folio must be of a speaker before a line gets that character's voice. Preparing a book skips the steps that are switched off. What a reader is waiting for always goes ahead, and *Run now* starts any waiting job early.
- **Server health.** Server admin → Health & backups shows whether Kokoro, the AI models and backups are working, what uses the disk, and recent errors. It also restores a backup: one from the list, or a full backup zip from another server. The current database is saved first, so a restore can be undone.
- **Activity log.** Sign-ins, failed tries and admin changes, kept for a year.
- **Everyday tools.** Upload progress for big batches, bulk edits (select many books, then shelve, tag, mark finished or unread, share, or delete), and a duplicate finder that merges copies while keeping tags, shelves, progress and notes.
- **Installable app with offline reading.** Install Folio from the browser on a phone or computer. Mark books "Available offline" and they open without a connection; progress made offline syncs when you're back.
- **API ready for a mobile app.** Everything is a JSON endpoint, and `/api/auth/login` issues bearer tokens.

Kindle books are turned into EPUBs inside Folio, with no other program needed. An uploaded one is kept as the EPUB only, and its download is that EPUB. In a library folder the Kindle file is left alone and the EPUB goes in Folio's own storage; when the same book is there as an EPUB too, or in several Kindle formats, Folio takes the EPUB, or else the newest Kindle one. Copy-protected (DRM) books are refused, and so are KFX, Topaz and Print Replica files.

## Run it

### With Docker (recommended for your server)

```bash
docker compose up -d --build
```

Open http://your-server:8080, create your account, and add books. Everything (database, books, covers) lives in `./data`, so back up that folder.

To use books you already have on the server, give the container their folder under `volumes:` in `docker-compose.yml`, for example `- /srv/books:/books:ro`, then add `/books` under Server admin → Library folders. `:ro` means read-only, which is all Folio needs. The container runs as user 1654, so the files must be readable by everyone or by that user.

Put it behind a reverse proxy with HTTPS (Caddy, nginx, Traefik, or a Cloudflare/Tailscale tunnel) before exposing it to the internet. Forwarded headers are already honoured.

### From source

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
dotnet run --project src/Folio.Web
# then open the URL it prints, e.g. http://localhost:5203
dotnet test
```

## Settings

Set in `appsettings.json` or as environment variables (`Folio__DataPath` etc.). For most of these the admin page can change the value later, and what is saved there wins; `DataPath`, `Ai:ContextSize` and the search and name models are only set here.

| Setting | Default | Meaning |
|---|---|---|
| `Folio:DataPath` | `data` | Folder for the SQLite database, book files and covers |
| `Folio:AllowRegistration` | `false` | Allow more accounts after the first one |
| `Folio:MaxUploadMb` | `200` | Largest book file accepted |
| `Folio:Backups:IntervalHours` | `24` | How often the database is backed up automatically (0 turns it off) |
| `Folio:Backups:Keep` | `14` | How many automatic backups to keep |
| `Folio:Tts:KokoroUrl` | empty | Address of a Kokoro-FastAPI server, e.g. `http://kokoro:8880`. Empty: device voices only. The admin page can change it |
| `Folio:Tts:DefaultVoice` | `af_heart` | Kokoro voice used until a reader picks one |
| `Folio:Tts:CacheMb` | `1024` | Space for saved narration audio; the least recently played is removed first |
| `Folio:Tts:MaxConcurrent` | `2` | Passages Kokoro works on at once |
| `Folio:Ai:Enabled` | `false` | Local AI for recaps. The admin page can change it |
| `Folio:Ai:ModelUrl` | Qwen3.5 2B Q4_K_M | https link to a GGUF model, downloaded into `DataPath/models` |
| `Folio:Ai:ContextSize` | `8192` | Tokens the model reads at once. 8192 lets most chapters be read in one go; it takes about 200 MB more memory than 4096 |
| `Folio:Ai:GpuLayers` | `0` | Layers on the GPU (0 = CPU only) |
| `Folio:Ai:Threads` | `0` | CPU threads (0 = Folio times a few counts when the model loads and keeps the quickest) |
| `Folio:Ai:Parallel` | `4` | Pieces of writing the model works on at once (a chapter's summary and glossary, the characters' descriptions) |
| `Folio:Ai:SummarizeOnAdd` | `false` | Prepare every new book as it is added (see *Prepare this book*), instead of only summarizing the ones being read |
| `Folio:Ai:SpeakerPicks` | `false` | Let the model's pick count for lines the text leaves unsure about who is speaking (more voices, more wrong ones). The admin page can change it |
| `Folio:Smtp:Host`, `Port`, `Username`, `Password`, `From` | empty | Mail server for password-reset emails. Without it, the admin resets passwords instead |

`DataPath/keys` holds the keys that lock sign-in cookies and the saved mail password. Keep the folder when you move the server, or everyone signs in again and the mail password has to be entered again. It is not part of backups.

## API

All endpoints need a signed-in user: either the website cookie (writes also need the `X-CSRF-TOKEN` header) or `Authorization: Bearer <token>`.

| Area | Endpoints |
|---|---|
| Auth | `POST /api/auth/register` (`?invite=` when sign-up is closed), `/login`, `/refresh` (ASP.NET Core Identity) |
| Books | `GET /api/books?q=&tag=&status=&sort=&desc=`, `POST /api/books` (multipart `files`), `GET/PATCH/DELETE /api/books/{id}`, `GET /file`, `GET/PUT /cover`, `GET/PUT /progress`, `GET /pages`, `GET /pages/{n}` (comics), `GET /search?q=`, `POST /metadata` |
| Shelves | `GET/POST /api/shelves`, `GET/PATCH/DELETE /api/shelves/{id}`, `PUT/DELETE /api/shelves/{id}/books/{bookId}`, `PUT /api/shelves/{id}/books` (order), `PUT /api/shelves/order`. Smart shelves: send `rules` (`{any, rules: [{field, op, value}]}`) when creating or changing one, `POST /api/shelves/preview` (rules → the books that fit), `GET /api/shelves/choices` |
| Notes | `GET/POST /api/books/{id}/annotations`, `PATCH/DELETE /api/annotations/{id}`, `GET /api/books/{id}/annotations.md`, `GET /api/annotations.md` |
| Home | `GET /api/home` (rows and their books), `PUT /api/me/home` (`{rows: [{key, on}]}` in order) |
| Series and authors | `GET /api/series`, `GET /api/series?name=`, `POST /api/series/check` (`{name}`, asks Open Library), `GET /api/authors` |
| Reader look | `GET/PUT /api/me/reader` (presets and the last look, as JSON), `GET/POST /api/me/fonts` (`POST ?name=` with the font file as the body), `GET/DELETE /api/me/fonts/{id}` |
| Stats | `POST /api/books/{id}/activity` (`{seconds, pages, date}`), `GET /api/stats?year=&tz=`, `PUT /api/stats/goal` |
| Tools | `POST /api/books/bulk`, `GET /api/duplicates`, `POST /api/duplicates/merge`, `POST /api/duplicates/dismiss`, `GET /api/export.zip` |
| Character voices | `GET/PUT /api/books/{id}/cast` (your own settings for a book, as JSON), `GET/PUT /api/me/listen` (your listening defaults); admin `PUT /api/admin/tts` takes `hiddenVoices`; `GET /api/books/{id}/speakers` (who says each line, with your saved corrections taken as facts), `POST` it `{fixes: {quoteKey: name}}` for corrections not saved yet |
| Prepare a book | `GET /api/books/{id}/listen-ai` (speakers, moods, character voices and name suggestions made so far, plus the job's progress), `POST` to prepare the book or carry on (`?href=` is the chapter to start with) |
| Story and glossary | `GET /api/books/{id}/story?href=` (summaries and glossary before that chapter; starts any missing ones in the background), `POST /api/books/{id}/whois` `{name, href, offset, quote}` → a job to watch at `/api/jobs/{id}` |
| Jobs & AI | admin: `GET /api/admin/jobs`, `POST /api/admin/jobs/{pause,resume,index-all,summarize-all}` (`summarize-all` prepares every book), `POST /api/admin/jobs/{id}/{cancel,rerun,run-now}`, `DELETE /api/admin/jobs/finished`, `GET/PUT /api/admin/ai`, `POST /api/admin/ai/{download,test}` |
| Recaps | `POST /api/books/{id}/recap` (`{href, offset, quote}` → a finished recap, or a job to watch), `GET /api/jobs/{id}`, `GET /api/ai` |
| Narration | `GET /api/tts` (Kokoro status and voices), `POST /api/tts/speech` (`{text, voice}` → MP3), admin: `GET/PUT /api/admin/tts`, `POST /api/admin/tts/test`, `DELETE /api/admin/tts/cache` |
| Admin | `GET/POST /api/admin/users`, `POST /users/{id}/reset-password`, `PUT /users/{id}/admin`, `PUT /users/{id}/lock`, `DELETE /users/{id}`, `PUT /users/{id}/storage`, `GET/POST /api/admin/invites`, `DELETE /api/admin/invites/{id}`, `GET /api/admin/activity?kind=&before=`, `GET/PUT /api/admin/settings`, `PUT /api/admin/settings/email`, `POST /api/admin/settings/email/test` |
| Library folders | admin: `GET/POST /api/admin/folders` (`{path, ownerId, shared}`), `PATCH /{id}` (`{path, shared}`), `DELETE /{id}` (its books leave Folio, the files stay), `POST /{id}/scan` (`?again=true` also retries files left out), `GET /{id}/files` (missing or left out), `DELETE /{id}/missing` |
| Health and backups | admin: `GET /api/admin/health`, `DELETE /api/admin/health/problems`, `GET/POST /api/admin/backups`, `GET /api/admin/backup.zip`, `POST /api/admin/backups/{name}/restore`, `POST /api/admin/restore` (a backup file as the request body) |
| Other | `GET /api/search?q=`, `GET /api/tags`, `GET/POST /api/tags/suggestions` (`{name, add, dismiss}`), `GET /api/books/{id}/tag-suggestions`, `GET /api/metadata/search?title=&author=&isbn=`, `GET /api/dictionary/{word}` |

## Project layout

```
src/Folio.Web
  Api/          JSON endpoints, auth setup, registration gate, CSRF filter
  Data/         EF Core DbContext + migrations (SQLite)
  Domain/       Book, Shelf, Annotation, ReadingProgress, settings and reading days
  Services/     Import, EPUB/PDF/CBZ handlers, search index (SQLite FTS5), stats, backups and export,
                library tools (bulk, duplicates), accounts and email, Open Library and dictionary clients
  Pages/        Library, Shelves, Books/Details, Notes, Search, Read, Stats, Duplicates, Admin, Identity UI
  wwwroot/      CSS, JS (bookcase.js, shuffle.js, stats.js, offline.js, listen.js, speakers.js, voices.js, book-voices.js, reader-shell.js + reader-epub/pdf/cbz.js),
                sw.js + manifest (installable app), vendored epub.js, JSZip, pdf.js, qrcode-generator
tests/Folio.Tests  Integration tests (WebApplicationFactory)
```

## Roadmap

1. **Google library import.** Google Play Books has no API to download the files you uploaded there, so the reliable route is a Google Drive folder: connect Drive once (read-only), pick a folder, and Folio imports new EPUBs from it on a schedule. DRM-free books bought on Play can be downloaded as EPUB from the Play Books website and added the same way.
2. **Android app.** A .NET MAUI app (still C#) that signs in with the bearer-token API, downloads books for offline reading, and plays narration in the background with lock-screen controls (Kokoro from the server, or Android's own voices). Published to Google Play.
3. **Later ideas.** Accessibility pass, CBR comics, OPDS feed for other reader apps, Send-to-Folio by email.
