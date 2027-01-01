namespace TelegramSavedMessagesArchiver.Services;

public sealed class AsyncPauseGate
{
    private readonly object _sync = new();
    private TaskCompletionSource _resume = CompletedSource();

    public bool IsPaused
    {
        get
        {
            lock (_sync)
                return !_resume.Task.IsCompleted;
        }
    }

    public void Pause()
    {
        lock (_sync)
        {
            if (_resume.Task.IsCompleted)
                _resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public void Resume()
    {
        TaskCompletionSource source;
        lock (_sync)
            source = _resume;
        source.TrySetResult();
    }

    public Task WaitAsync(CancellationToken cancellationToken)
    {
        Task task;
        lock (_sync)
            task = _resume.Task;
        return task.WaitAsync(cancellationToken);
    }

    public void WaitSynchronously(CancellationToken cancellationToken)
    {
        Task task;
        lock (_sync)
            task = _resume.Task;
        task.WaitAsync(cancellationToken).GetAwaiter().GetResult();
    }

    private static TaskCompletionSource CompletedSource()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }
}
