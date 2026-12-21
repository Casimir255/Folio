using Folio.Web.Api;
using Folio.Web.Data;
using Folio.Web.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<FolioOptions>(builder.Configuration.GetSection(FolioOptions.Section));
var folio = builder.Configuration.GetSection(FolioOptions.Section).Get<FolioOptions>() ?? new FolioOptions();
var dataPath = Path.GetFullPath(folio.DataPath);
Directory.CreateDirectory(dataPath);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? $"Data Source={Path.Combine(dataPath, "folio.db")}";
builder.Services.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(connectionString));
builder.Services.AddDatabaseDeveloperPageExceptionFilter();

builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
builder.Services.AddFolioAuth();
builder.Services.AddScoped<RegistrationGate>();
builder.Services.AddSingleton<BookStorage>();
builder.Services.AddSingleton<EpubMetadataReader>();
builder.Services.AddScoped<BookImportService>();

builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = (long)folio.MaxUploadMb * 1024 * 1024 * 20);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = (long)folio.MaxUploadMb * 1024 * 1024 * 20);

builder.Services.AddRazorPages(o =>
{
    o.Conventions.AuthorizeFolder("/");
    o.Conventions.AllowAnonymousToAreaFolder("Identity", "/Account");
    o.Conventions.AllowAnonymousToPage("/Error");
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
}

app.UseForwardedHeaders();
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
app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorPages().WithStaticAssets();
app.MapGroup("/api/auth").MapIdentityApi<IdentityUser>();
app.MapBookApi();
app.MapGet("/healthz", () => Results.Ok(new { status = "ok" })).AllowAnonymous();

app.Run();

public partial class Program;
