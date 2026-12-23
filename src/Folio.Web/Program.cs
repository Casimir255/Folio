using Folio.Web.Api;
using Folio.Web.Data;
using Folio.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// The latest warnings and errors, for the health page.
var problems = new RecentProblems();
builder.Services.AddSingleton(problems);
builder.Logging.AddProvider(problems);

builder.Services.Configure<FolioOptions>(builder.Configuration.GetSection(FolioOptions.Section));
var folio = builder.Configuration.GetSection(FolioOptions.Section).Get<FolioOptions>() ?? new FolioOptions();
var dataPath = Path.GetFullPath(folio.DataPath);
Directory.CreateDirectory(dataPath);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? $"Data Source={Path.Combine(dataPath, "folio.db")}";
builder.Services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(connectionString));
builder.Services.AddDatabaseDeveloperPageExceptionFilter();

builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
// Sign-in cookies and the saved mail password are locked with these keys. Kept with the data, so replacing the
// container doesn't sign everyone out or lose the password.
builder.Services.AddDataProtection().PersistKeysToFileSystem(Directory.CreateDirectory(Path.Combine(dataPath, "keys")));
builder.Services.AddFolioAuth();
builder.Services.AddScoped<RegistrationGate>();
builder.Services.AddSingleton<SettingsCache>();
builder.Services.AddScoped<ServerSettings>();
builder.Services.AddSingleton<ActivityLog>();
builder.Services.AddScoped<InviteService>();
builder.Services.AddScoped<StorageLimits>();
builder.Services.AddScoped<AdminService>();
builder.Services.AddScoped<BackupService>();
builder.Services.AddScoped<RestoreService>();
builder.Services.AddScoped<HealthService>();
builder.Services.AddScoped<LibraryExporter>();
builder.Services.AddScoped<LibraryTools>();
builder.Services.AddHostedService<AutomaticBackupService>();
builder.Services.AddSingleton<BookStorage>();
builder.Services.AddSingleton<CoverThumbs>();
builder.Services.AddSingleton<IFormatHandler, EpubHandler>();
builder.Services.AddSingleton<IFormatHandler, PdfHandler>();
builder.Services.AddSingleton<IFormatHandler, CbzHandler>();
builder.Services.AddSingleton<FormatRegistry>();
builder.Services.AddScoped<SearchIndex>();
// Background jobs and the local AI model (runs in-process with LLamaSharp; nothing leaves the server).
builder.Services.AddSingleton<JobRunner>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<JobRunner>());
builder.Services.AddScoped<JobQueue>();
builder.Services.AddScoped<IJobHandler, IndexJob>();
builder.Services.AddScoped<IJobHandler, SummarizeJob>();
builder.Services.AddScoped<IJobHandler, RecapJob>();
builder.Services.AddScoped<IJobHandler, DownloadModelJob>();
builder.Services.AddScoped<IJobHandler, PrepareJob>();
builder.Services.AddScoped<ListenAiService>();
builder.Services.AddScoped<StoryService>();
builder.Services.AddSingleton<ITextEmbedder, LlamaEmbedderService>();
builder.Services.AddSingleton<VectorIndex>();
builder.Services.AddSingleton<Subjects>();
builder.Services.AddScoped<BookVectors>();
builder.Services.AddScoped<SmartShelves>();
builder.Services.AddScoped<TagSuggester>();
builder.Services.AddScoped<IJobHandler, EmbedJob>();
builder.Services.AddSingleton<INameFinder, OnnxNameFinder>();
builder.Services.AddScoped<IJobHandler, FindNamesJob>();
builder.Services.AddScoped<IJobHandler, WhoIsJob>();
builder.Services.AddScoped<AiSettings>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ListeningMonitor>();
builder.Services.AddScoped<AiSchedule>();
builder.Services.AddScoped<RecapService>();
builder.Services.AddSingleton<ITextGenerator, LlamaTextGenerator>();
builder.Services.AddHttpClient(DownloadModelJob.ClientName, c =>
{
    c.Timeout = Timeout.InfiniteTimeSpan;
    c.DefaultRequestHeaders.UserAgent.ParseAdd("Folio/1.0 (self-hosted ebook library)");
});
builder.Services.AddMemoryCache();
builder.Services.AddHttpClient<OpenLibraryClient>(c =>
{
    c.BaseAddress = new Uri("https://openlibrary.org/");
    c.Timeout = TimeSpan.FromSeconds(15);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("Folio/1.0 (self-hosted ebook library)");
});
builder.Services.AddHttpClient<DictionaryClient>(c =>
{
    c.BaseAddress = new Uri("https://api.dictionaryapi.dev/");
    c.Timeout = TimeSpan.FromSeconds(10);
});
builder.Services.AddScoped<BookImportService>();
builder.Services.AddScoped<LibraryFolders>();
builder.Services.AddScoped<IJobHandler, ScanFolderJob>();
builder.Services.AddSingleton<FolderWatcher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<FolderWatcher>());
builder.Services.AddScoped<Library>();
builder.Services.AddScoped<ShelfQueries>();
builder.Services.AddScoped<ReaderFonts>();
builder.Services.AddScoped<SeriesService>();
builder.Services.AddScoped<HomePage>();
builder.Services.AddScoped<StatsService>();
builder.Services.AddScoped<NarrationService>();
builder.Services.AddHttpClient<KokoroClient>(c => c.Timeout = TimeSpan.FromMinutes(3));

builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = FolioOptions.RequestLimit(folio.MaxUploadMb));
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = FolioOptions.RequestLimit(folio.MaxUploadMb));

// Pages and API answers are mostly text and shrink a lot (the library page about twenty times).
// Fine over HTTPS here: the one secret in a page, the antiforgery token, is encrypted afresh for every response.
builder.Services.AddResponseCompression(o => o.EnableForHttps = true);
// The quickest setting barely shrinks a page (415 KB for a 1,000-book library); this one gets it to about 150 KB for a few milliseconds more.
builder.Services.Configure<Microsoft.AspNetCore.ResponseCompression.BrotliCompressionProviderOptions>(o => o.Level = System.IO.Compression.CompressionLevel.Optimal);
builder.Services.Configure<Microsoft.AspNetCore.ResponseCompression.GzipCompressionProviderOptions>(o => o.Level = System.IO.Compression.CompressionLevel.Optimal);

builder.Services.AddRazorPages(o =>
{
    o.Conventions.AuthorizeFolder("/");
    o.Conventions.AllowAnonymousToAreaFolder("Identity", "/Account");
    o.Conventions.AllowAnonymousToPage("/Error");
    o.Conventions.AuthorizeFolder("/Admin", AuthSetup.AdminPolicy);
});

builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    // Typical self-hosting runs behind a reverse proxy (Caddy, nginx, Traefik) or a tunnel.
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.Migrate();
    await AccountSetup.EnsureAdminAsync(scope.ServiceProvider);
}

app.UseForwardedHeaders();
app.UseResponseCompression();
if (app.Environment.IsDevelopment())
{
    app.UseMigrationsEndPoint();
}
else
{
    app.UseExceptionHandler("/Error");
}

app.UseRouting();
app.UseAuthentication();
app.UseRegistrationGate();
app.UseAuthorization();
app.UseAdminTwoFactor();
app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorPages().WithStaticAssets();
app.MapGroup("/api/auth").MapIdentityApi<IdentityUser>();
app.MapInviteLinks();
app.MapFolioApi();
app.MapAdminApi();
app.MapFolderApi();
app.MapGet("/healthz", () => Results.Ok(new { status = "ok" })).AllowAnonymous();

app.Run();

public partial class Program;
