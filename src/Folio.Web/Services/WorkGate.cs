namespace Folio.Web.Services;

/// <summary>Lets a limited number of things happen at once, where the limit can change while it is in use.</summary>
public sealed class WorkGate
{
    private readonly Lock _lock = new();
    private readonly Queue<TaskCompletionSource> _waiting = new();
    private int _limit = 1, _busy;

    /// <summary>Waits for a free place. The limit given here applies from now on, to everyone.</summary>
    public Task EnterAsync(int limit)
    {
        lock (_lock)
        {
            _limit = Math.Max(1, limit);
            LetIn();
            if (_busy < _limit) { _busy++; return Task.CompletedTask; }
            var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiting.Enqueue(turn);
            return turn.Task;
        }
    }

    public void Exit()
    {
        lock (_lock) { _busy--; LetIn(); }
    }

    private void LetIn()
    {
        while (_busy < _limit && _waiting.TryDequeue(out var next)) { _busy++; next.SetResult(); }
    }
}
