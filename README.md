# Folio

A self-hosted ebook library and reader, written in C# (ASP.NET Core, .NET 10).

Upload your EPUBs, browse them as a cover grid, and read them in the browser. Your place in each book is saved on the server, so you can pick up on any device.

## What works today

- **Accounts.** Sign in with email and password. The first account can always be created; after that, sign-up is closed unless `Folio:AllowRegistration` is `true`. Each account has its own library.
- **Library.** Cover grid, search by title or author, a "Continue reading" card, drag-and-drop or multi-file upload, download and delete.
- **Import.** Reads title, authors, publisher, language, description and cover from each EPUB. Skips duplicates (same file hash) and rejects files that aren't valid EPUBs.
- **Reader.** Paginated or scrolling layout, light / sepia / dark themes, text size, publisher or custom fonts, table of contents, position slider, keyboard and swipe page turns. Two-page spreads on wide screens. Built on [epub.js](https://github.com/futurepress/epub.js).
- **Reading progress.** Saved to the server as you read (EPUB CFI + percent), restored when you reopen the book.
- **API ready for a mobile app.** Every library action is a JSON endpoint under `/api/books`, and `/api/auth/login` issues bearer tokens, so an Android app can use the same server.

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
dotnet test   # 8 API tests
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

| Method | Path | |
|---|---|---|
| POST | `/api/auth/register`, `/api/auth/login`, `/api/auth/refresh` | ASP.NET Core Identity endpoints; login returns `accessToken` and `refreshToken` |
| GET | `/api/books?q=` | List books with progress |
| POST | `/api/books` | Upload one or more files (`multipart/form-data`, field `files`) |
| GET | `/api/books/{id}` | One book |
| DELETE | `/api/books/{id}` | Remove a book and its file |
| GET | `/api/books/{id}/file` | The EPUB |
| GET | `/api/books/{id}/cover` | Cover image |
| GET / PUT | `/api/books/{id}/progress` | `{ "location": "epubcfi(...)", "percent": 0.42 }` |

## Project layout

```
src/Folio.Web
  Api/          JSON endpoints, auth setup, registration gate, CSRF filter
  Data/         EF Core DbContext + migrations (SQLite)
  Domain/       Book, ReadingProgress
  Services/     EPUB import, metadata reader, file storage
  Pages/        Razor pages: library (Index), reader (Read), Identity UI
  wwwroot/      CSS, JS (library.js, reader.js), vendored epub.js + JSZip
tests/Folio.Tests  Integration tests (WebApplicationFactory)
```

## Roadmap

1. **Google library import.** Google Play Books has no API to download the files you uploaded there, so the reliable route is a Google Drive folder: connect Drive once (read-only), pick a folder, and Folio imports new EPUBs from it on a schedule. DRM-free books bought on Play can be downloaded as EPUB from the Play Books website and added the same way.
2. **Listen mode (AI narration).** A self-hosted TTS server (Kokoro or Chatterbox, run in Docker next to Folio) turns each paragraph into audio. Folio splits chapters into paragraphs, asks for a few paragraphs ahead, caches the audio, and highlights the paragraph being read. Play, pause, skip by paragraph and change speed (0.5x to 3x) without changing pitch. Reading and listening share one position, so switching is instant.
3. **Android app.** A .NET MAUI app (still C#) that signs in with the bearer-token API, downloads books for offline reading, and plays narration in the background with lock-screen controls. Published to Google Play.
4. **Later ideas.** Highlights and notes, collections/shelves, series, metadata editing and lookup, OPDS feed for other reader apps, PDF and comic support, Send-to-Folio by email, reading stats.
