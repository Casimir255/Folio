using Folio.Web.Services;
using LLama;
using LLama.Common;

namespace Folio.Tests;

/// <summary>
/// Checks on the engine that need a real model, so they only run when asked: FOLIO_ENGINE_MODEL is a model file.
/// </summary>
public class AiEngineReal
{
    private const string System = "You help cast voice actors for audiobooks. Answer with exactly one line: gender | age | voice.";

    private static AiAsk[] Asks(int count) => [.. Enumerable.Range(0, count).Select(i => new AiAsk(
        $"Character: Person{i}\n\nPassages:\n{string.Concat(Enumerable.Repeat($"Person{i} walked down to the harbour in the grey morning and spoke to nobody on the way. ", 45))}\n\nAnswer: gender | age | voice", 24))];

    [Fact]
    public async Task A_stop_part_way_leaves_nothing_behind_for_the_next_ask()
    {
        if (Environment.GetEnvironmentVariable("FOLIO_ENGINE_MODEL") is not { Length: > 0 } path) return;
        using var weights = await LLamaWeights.LoadFromFileAsync(new ModelParams(path));
        using var engine = new LlamaEngine(weights, path, 8192, 0, Math.Max(1, Environment.ProcessorCount - 1), 4);

        // Stopped at three different moments: while the shared start is read, while the asks are read, while they are written.
        foreach (var after in new[] { 0.3, 4, 12 })
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(after));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.AskAsync(System, "", Asks(8), stop.Token));
            var answers = await engine.AskAsync(System, "", Asks(5), CancellationToken.None);
            Assert.All(answers, a => Assert.False(string.IsNullOrWhiteSpace(a.Text)));
        }
        Assert.True(engine.Restarts > 0);
    }
}
