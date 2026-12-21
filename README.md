# Folio

A self-hosted ebook library and reader, written in C# (ASP.NET Core, .NET 10).

Upload your EPUBs, browse them as a cover grid, and read them in the browser. Your place in each book is saved on the server, so you can pick up on any device.

## What works today

- **Bookshelves.** Make your own shelves (Favorites, Sci-fi, Book club…) and see them as real wooden bookcases with book spines. Spine colours come from each cover, thickness from the page count. Pick the wood (oak, walnut, cherry, maple, white, black), switch between spines and face-out covers, drag books between shelves to add them, drag within a shelf to arrange them, and drag shelves to reorder them. Automatic shelves show what you're reading, what you've finished, and what isn't shelved yet.
- **Library.** Cover grid or bookcase view, sort by recently added, recently read, title, author (by last name), series, progress or rating, and filter by reading status, tag or text.
- **Book details.** Edit title, authors, series and number, year, publisher, ISBN, language and description. Star ratings, tags, shelf membership, custom cover upload, and **Find details online** (Open Library) to fill in missing info and covers.
- **Formats.** EPUB, PDF and CBZ comics. PDFs get a cover drawn from page 1; comics read their ComicInfo.xml (title, series, number, writer).
- **Reader.** EPUB: pages or scroll, light/sepia/dark, text size, line spacing, fonts, table of contents. PDF: fit page or width, zoom, outline, dark mode. Comics: fit height or width, one or two pages, manga (right-to-left) mode.
- **Highlights, notes and bookmarks.** Select text for five highlight colours or a note, tap a highlight to change or delete it, bookmark any page, see them all in the reader or on the Notes page, and export as Markdown per book or all at once.
- **Dictionary.** Double-click a word (or select it and tap Define) for its definition, from the Free Dictionary API.
- **Full-text search.** Search the text of every EPUB and PDF in your library, or inside the book you're reading. Results jump to the passage.
- **Reading progress.** Saved to the server as you read and restored on any device.
- **Shelf decor and Shelf shuffle.** Each shelf can wear decorations: holiday lights, snow, flowers, plants, autumn pumpkins, candles, or "Seasonal", which changes with the month. Shelf shuffle (on the Shelves page, each shelf, and the library ⋯ menu) runs a light along your shelves and picks a random unread book.
- **Reading stats and goals.** From Folio's own data only: time with a book open (counted while you're active), page turns, books finished, a yearly goal with an on-pace marker, current and best streaks, minutes per day for the last 30 days, a calendar of the whole year, and most-read authors and tags.
- **Accounts and admin.** The first account becomes the admin. The admin page adds people, resets passwords (gives a temporary one), makes or removes admins, locks or deletes accounts, and opens or closes sign-up. Each person has their own library, shelves, notes and progress.
- **Family sharing.** Share any of your books with everyone on the server. They can read it and keep their own place, notes and shelves; only you can edit or remove it. The library can show everyone's books, only yours, or only shared ones.
- **Two-factor sign-in and password reset.** Authenticator-app codes with a QR code, recovery codes, and password-reset emails when SMTP is configured.
- **Backups and export.** Automatic daily database backups (keeps 14), "Back up now", and a one-click full backup zip with the database, every book and cover. Anyone can export their own library as a zip (books named "Author - Title", covers, library.json, notes in Markdown).
- **Everyday tools.** Upload progress for big batches, bulk edits (select many books, then shelve, tag, mark finished or unread, share, or delete), and a duplicate finder that merges copies while keeping tags, shelves, progress and notes.
- **Installable app with offline reading.** Install Folio from the browser on a phone or computer. Mark books "Available offline" and they open without a connection; progress made offline syncs when you're back.
- **API ready for a mobile app.** Everything is a JSON endpoint, and `/api/auth/login` issues bearer tokens.

MOBI isn't supported yet: there's no maintained .NET reader for it. Convert MOBI files to EPUB first (Calibre's `ebook-convert` does this).

## Run it

### With Docker (recommended for your server)

```bash
docker compose up -d --build
```

Open http://your-server:8080, create your account, and add books. Everything (database, books, covers) lives in `./data`, so back up that folder.

Put it behind a reverse proxy with HTTPS (Caddy, nginx, Traefik, or a Cloudflare/Tailscale tunnel) before exposing it to the internet. Forwarded headers are already honoured.

### From source

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
dotnet run --project src/Folio.Web
# then open the URL it prints, e.g. http://localhost:5203
dotnet test   # 40 tests
```

## Settings

Set in `appsettings.json` or as environment variables (`Folio__DataPath` etc.).

| Setting | Default | Meaning |
|---|---|---|
| `Folio:DataPath` | `data` | Folder for the SQLite database, book files and covers |
| `Folio:AllowRegistration` | `false` | Allow more accounts after the first one |
| `Folio:MaxUploadMb` | `200` | Largest book file accepted |
| `Folio:Backups:IntervalHours` | `24` | How often the database is backed up automatically (0 turns it off) |
| `Folio:Backups:Keep` | `14` | How many automatic backups to keep |
| `Folio:Smtp:Host`, `Port`, `Username`, `Password`, `From` | empty | Mail server for password-reset emails. Without it, the admin resets passwords instead |

`Folio:AllowRegistration` is only the starting value: the admin page can open or close sign-up at any time.

## API

All endpoints need a signed-in user: either the website cookie (writes also need the `X-CSRF-TOKEN` header) or `Authorization: Bearer <token>`.

| Area | Endpoints |
|---|---|
| Auth | `POST /api/auth/register`, `/login`, `/refresh` (ASP.NET Core Identity) |
| Books | `GET /api/books?q=&tag=&status=&sort=&desc=`, `POST /api/books` (multipart `files`), `GET/PATCH/DELETE /api/books/{id}`, `GET /file`, `GET/PUT /cover`, `GET/PUT /progress`, `GET /pages`, `GET /pages/{n}` (comics), `GET /search?q=`, `POST /metadata` |
| Shelves | `GET/POST /api/shelves`, `GET/PATCH/DELETE /api/shelves/{id}`, `PUT/DELETE /api/shelves/{id}/books/{bookId}`, `PUT /api/shelves/{id}/books` (order), `PUT /api/shelves/order` |
| Notes | `GET/POST /api/books/{id}/annotations`, `PATCH/DELETE /api/annotations/{id}`, `GET /api/books/{id}/annotations.md`, `GET /api/annotations.md` |
| Stats | `POST /api/books/{id}/activity` (`{seconds, pages, date}`), `GET /api/stats?year=&tz=`, `PUT /api/stats/goal` |
| Tools | `POST /api/books/bulk`, `GET /api/duplicates`, `POST /api/duplicates/merge`, `POST /api/duplicates/dismiss`, `GET /api/export.zip` |
| Admin | `GET/POST /api/admin/users`, `POST /users/{id}/reset-password`, `PUT /users/{id}/admin`, `PUT /users/{id}/lock`, `DELETE /users/{id}`, `GET/PUT /api/admin/settings`, `GET/POST /api/admin/backups`, `GET /api/admin/backup.zip` |
| Other | `GET /api/search?q=`, `GET /api/tags`, `GET /api/metadata/search?title=&author=&isbn=`, `GET /api/dictionary/{word}` |

## Project layout

```
src/Folio.Web
  Api/          JSON endpoints, auth setup, registration gate, CSRF filter
  Data/         EF Core DbContext + migrations (SQLite)
  Domain/       Book, Shelf, Annotation, ReadingProgress, settings and reading days
  Services/     Import, EPUB/PDF/CBZ handlers, search index (SQLite FTS5), stats, backups and export,
                library tools (bulk, duplicates), accounts and email, Open Library and dictionary clients
  Pages/        Library, Shelves, Books/Details, Notes, Search, Read, Stats, Duplicates, Admin, Identity UI
  wwwroot/      CSS, JS (bookcase.js, shuffle.js, stats.js, offline.js, reader-shell.js + reader-epub/pdf/cbz.js),
                sw.js + manifest (installable app), vendored epub.js, JSZip, pdf.js, qrcode-generator
tests/Folio.Tests  Integration tests (WebApplicationFactory)
```

## Roadmap

1. **Google library import.** Google Play Books has no API to download the files you uploaded there, so the reliable route is a Google Drive folder: connect Drive once (read-only), pick a folder, and Folio imports new EPUBs from it on a schedule. DRM-free books bought on Play can be downloaded as EPUB from the Play Books website and added the same way.
2. **Listen mode (AI narration).** A self-hosted TTS server (Kokoro or Chatterbox, run in Docker next to Folio) turns each paragraph into audio. Folio splits chapters into paragraphs, asks for a few paragraphs ahead, caches the audio, and highlights the paragraph being read. Play, pause, skip by paragraph and change speed (0.5x to 3x) without changing pitch. Reading and listening share one position, so switching is instant.
3. **Android app.** A .NET MAUI app (still C#) that signs in with the bearer-token API, downloads books for offline reading, and plays narration in the background with lock-screen controls. Published to Google Play.
4. **Later ideas.** Accessibility pass, MOBI via optional Calibre conversion, CBR comics, OPDS feed for other reader apps, Send-to-Folio by email.
