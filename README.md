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
- **Accounts.** The first account can always be created; after that sign-up is closed unless `Folio:AllowRegistration` is `true`. Each account has its own library, shelves and notes.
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
dotnet test   # 28 tests
```

## Settings

Set in `appsettings.json` or as environment variables (`Folio__DataPath` etc.).

| Setting | Default | Meaning |
|---|---|---|
| `Folio:DataPath` | `data` | Folder for the SQLite database, book files and covers |
| `Folio:AllowRegistration` | `false` | Allow more accounts after the first one |
| `Folio:MaxUploadMb` | `200` | Largest EPUB accepted |

## API

All endpoints need a signed-in user: either the website cookie (writes also need the `X-CSRF-TOKEN` header) or `Authorization: Bearer <token>`.

| Area | Endpoints |
|---|---|
| Auth | `POST /api/auth/register`, `/login`, `/refresh` (ASP.NET Core Identity) |
| Books | `GET /api/books?q=&tag=&status=&sort=&desc=`, `POST /api/books` (multipart `files`), `GET/PATCH/DELETE /api/books/{id}`, `GET /file`, `GET/PUT /cover`, `GET/PUT /progress`, `GET /pages`, `GET /pages/{n}` (comics), `GET /search?q=`, `POST /metadata` |
| Shelves | `GET/POST /api/shelves`, `GET/PATCH/DELETE /api/shelves/{id}`, `PUT/DELETE /api/shelves/{id}/books/{bookId}`, `PUT /api/shelves/{id}/books` (order), `PUT /api/shelves/order` |
| Notes | `GET/POST /api/books/{id}/annotations`, `PATCH/DELETE /api/annotations/{id}`, `GET /api/books/{id}/annotations.md`, `GET /api/annotations.md` |
| Other | `GET /api/search?q=`, `GET /api/tags`, `GET /api/metadata/search?title=&author=&isbn=`, `GET /api/dictionary/{word}` |

## Project layout

```
src/Folio.Web
  Api/          JSON endpoints, auth setup, registration gate, CSRF filter
  Data/         EF Core DbContext + migrations (SQLite)
  Domain/       Book, ReadingProgress
  Services/     Import, EPUB/PDF/CBZ handlers, search index (SQLite FTS5), Open Library and dictionary clients
  Pages/        Library, Shelves, Books/Details, Notes, Search, Read, Identity UI
  wwwroot/      CSS, JS (bookcase.js, reader-shell.js + reader-epub/pdf/cbz.js), vendored epub.js, JSZip, pdf.js
tests/Folio.Tests  Integration tests (WebApplicationFactory)
```

## Roadmap

1. **Google library import.** Google Play Books has no API to download the files you uploaded there, so the reliable route is a Google Drive folder: connect Drive once (read-only), pick a folder, and Folio imports new EPUBs from it on a schedule. DRM-free books bought on Play can be downloaded as EPUB from the Play Books website and added the same way.
2. **Listen mode (AI narration).** A self-hosted TTS server (Kokoro or Chatterbox, run in Docker next to Folio) turns each paragraph into audio. Folio splits chapters into paragraphs, asks for a few paragraphs ahead, caches the audio, and highlights the paragraph being read. Play, pause, skip by paragraph and change speed (0.5x to 3x) without changing pitch. Reading and listening share one position, so switching is instant.
3. **Android app.** A .NET MAUI app (still C#) that signs in with the bearer-token API, downloads books for offline reading, and plays narration in the background with lock-screen controls. Published to Google Play.
4. **Later ideas.** Reading stats and goals, MOBI via optional Calibre conversion, CBR comics, OPDS feed for other reader apps, Send-to-Folio by email.
