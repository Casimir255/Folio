using Folio.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Folio.Tests;

/// <summary>Runs the app against a throwaway data folder, with outside web services faked.</summary>
public class FolioFactory : WebApplicationFactory<Program>
{
    public string DataPath { get; } = Path.Combine(Path.GetTempPath(), "folio-tests-" + Guid.NewGuid().ToString("N"));
    public bool AllowRegistration { get; init; }
    public string? KokoroUrl { get; init; }

    /// <summary>Answers requests to Open Library, the dictionary and Kokoro instead of the real services.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage> Web { get; init; } = _ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Folio:DataPath", DataPath);
        builder.UseSetting("Folio:AllowRegistration", AllowRegistration.ToString());
        if (KokoroUrl is not null) builder.UseSetting("Folio:Tts:KokoroUrl", KokoroUrl);
        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient<OpenLibraryClient>().ConfigurePrimaryHttpMessageHandler(() => new FakeHandler(Web));
            services.AddHttpClient<DictionaryClient>().ConfigurePrimaryHttpMessageHandler(() => new FakeHandler(Web));
            services.AddHttpClient<KokoroClient>().ConfigurePrimaryHttpMessageHandler(() => new FakeHandler(Web));
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { Directory.Delete(DataPath, recursive: true); } catch { }
    }

    private class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }
}
