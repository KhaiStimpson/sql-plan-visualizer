namespace SqlPlanViz.Common;

/// <summary>
/// Lets one dialog show at a time: WinUI throws when a second one opens, which closes the app.
/// Use it from the UI thread only.
/// </summary>
public sealed class DialogGate
{
    private readonly Queue<TaskCompletionSource> _waiting = new();

    /// <summary>True while a dialog is showing, or the next one is about to.</summary>
    public bool IsOpen { get; private set; }

    /// <summary>
    /// Shows a dialog the user asked for. When one is already open the request is ignored, and the
    /// answer is <paramref name="ignored"/>.
    /// </summary>
    public Task<T> ShowAsync<T>(Func<Task<T>> show, T ignored) =>
        IsOpen ? Task.FromResult(ignored) : RunAsync(show);

    /// <summary>Shows a dialog with something the user must see, after any that is open.</summary>
    public async Task<T> ShowNextAsync<T>(Func<Task<T>> show)
    {
        if (IsOpen)
        {
            TaskCompletionSource turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiting.Enqueue(turn);
            await turn.Task;
        }

        return await RunAsync(show);
    }

    private async Task<T> RunAsync<T>(Func<Task<T>> show)
    {
        IsOpen = true;
        try
        {
            return await show();
        }
        finally
        {
            // Stays open for the next in line, so nothing can get in before it.
            if (_waiting.TryDequeue(out TaskCompletionSource? next))
            {
                next.SetResult();
            }
            else
            {
                IsOpen = false;
            }
        }
    }
}
