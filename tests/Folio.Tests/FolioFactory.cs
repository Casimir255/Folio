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
    /// <summary>
    /// A folder of real model files (a GGUF text model named <see cref="RealModel"/>, the search model and "names"):
    /// when set, the real local models run and nothing about AI is faked. For timing, never for the ordinary tests.
    /// </summary>
    public string? RealModels { get; init; }
    public string? RealModel { get; init; }

    /// <summary>Answers requests to Open Library, the dictionary and Kokoro instead of the real services.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage> Web { get; init; } = _ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Folio:DataPath", DataPath);
        builder.UseSetting("Folio:AllowRegistration", AllowRegistration.ToString());
        if (KokoroUrl is not null) builder.UseSetting("Folio:Tts:KokoroUrl", KokoroUrl);
        if (RealModels is not null)
        {
            // The app looks for its models in its own data folder: link the real ones in.
            var models = Directory.CreateDirectory(Path.Combine(DataPath, "models")).FullName;
            foreach (var entry in Directory.EnumerateFileSystemEntries(RealModels))
                if (Directory.Exists(entry)) Directory.CreateSymbolicLink(Path.Combine(models, Path.GetFileName(entry)), entry);
                else File.CreateSymbolicLink(Path.Combine(models, Path.GetFileName(entry)), entry);
            builder.UseSetting("Folio:Ai:Enabled", "true");
            builder.UseSetting("Folio:Ai:ModelUrl", $"https://models.example/{RealModel}");
        }
        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient<OpenLibraryClient>().ConfigurePrimaryHttpMessageHandler(() => new FakeHandler(Web));
            services.AddHttpClient<DictionaryClient>().ConfigurePrimaryHttpMessageHandler(() => new FakeHandler(Web));
            services.AddHttpClient<KokoroClient>().ConfigurePrimaryHttpMessageHandler(() => new FakeHandler(Web));
            services.AddHttpClient(DownloadModelJob.ClientName).ConfigurePrimaryHttpMessageHandler(() => new FakeHandler(Web));
            if (RealModels is not null) return;
            services.AddSingleton<ITextGenerator>(Ai);
            services.AddSingleton<INameFinder>(Names);
        });
    }

    /// <summary>Stands in for the local AI model.</summary>
    public FakeAi Ai { get; } = new();

    /// <summary>Stands in for the name finder model: names it should "find" and how often.</summary>
    public FakeNames Names { get; } = new();

    public class FakeNames : INameFinder
    {
        public Dictionary<string, int> Found { get; set; } = [];
        public int Runs;
        public bool Ready => true;
        public Task EnsureAsync(Func<double, string, Task>? progress, CancellationToken ct) => Task.CompletedTask;
        public Task<Dictionary<string, int>> FindAsync(IReadOnlyList<string> paragraphs, Func<double, Task>? progress, CancellationToken ct)
        {
            Interlocked.Increment(ref Runs);
            return Task.FromResult(new Dictionary<string, int>(Found));
        }
    }

    /// <summary>Waits until the background job queue has nothing left to do.</summary>
    public async Task WaitForJobsAsync(TimeSpan? timeout = null)
    {
        var until = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
        while (DateTime.UtcNow < until)
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<Folio.Web.Data.ApplicationDbContext>();
            if (!db.Jobs.Any(j => j.Status == Folio.Web.Domain.JobStatus.Queued || j.Status == Folio.Web.Domain.JobStatus.Running)) return;
            await Task.Delay(100);
        }
        throw new TimeoutException("Background jobs didn't finish.");
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { Directory.Delete(DataPath, recursive: true); } catch { }
    }

    public class FakeAi : ITextGenerator
    {
        public List<string> Prompts { get; } = [];
        public Func<string, string>? Reply { get; set; }
        public TimeSpan Delay { get; set; }

        public async Task<string> CompleteAsync(string system, string prompt, int maxTokens, CancellationToken ct)
        {
            lock (Prompts) Prompts.Add(prompt);
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
            return Reply?.Invoke(prompt) ?? $"Summary #{Prompts.Count}.";
        }

        public int CountTokens(string text) => text.Length / 4;

        /// <summary>Each text the model was handed to read, with how many things were asked about it in that one reading.</summary>
        public List<(string Shared, int Asks)> Readings { get; } = [];

        public async Task<AiAnswer[]> AskAsync(string system, string shared, IReadOnlyList<AiAsk> asks, CancellationToken ct)
        {
            lock (Readings) Readings.Add((shared, asks.Count));
            var answers = new AiAnswer[asks.Count];
            for (var i = 0; i < asks.Count; i++)
                answers[i] = asks[i].Options > 0
                    ? new AiAnswer("", (await ChooseAsync(system, shared, [new ChoiceQuestion(asks[i].Prompt, asks[i].Options)], ct))[0])
                    : new AiAnswer(await CompleteAsync(system, shared.Length > 0 ? shared + "\n\n" + asks[i].Prompt : asks[i].Prompt, asks[i].MaxTokens, ct), []);
            return answers;
        }

        /// <summary>The questions asked as lettered choices, and how to answer them (an even split when not set).</summary>
        public List<(string Shared, ChoiceQuestion Question)> Choices { get; } = [];
        public Func<string, ChoiceQuestion, double[]>? Pick { get; set; }

        public Task<double[][]> ChooseAsync(string system, string shared, IReadOnlyList<ChoiceQuestion> questions, CancellationToken ct)
        {
            lock (Choices) Choices.AddRange(questions.Select(q => (shared, q)));
            return Task.FromResult(questions.Select(q => Pick?.Invoke(shared, q) ?? [.. Enumerable.Repeat(1.0 / q.Options, q.Options)]).ToArray());
        }
    }

    private class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }
}
