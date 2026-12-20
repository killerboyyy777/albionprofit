using System.Diagnostics;

namespace AlbionProfit.App.Common;

/// <summary>
/// Coalesces rapid row selections into one refresh. A newer selection cancels the
/// pending work so an old row can never overwrite the current one.
/// </summary>
public sealed class SelectionDebouncer
{
    private readonly Func<string, CancellationToken, Task> _refresh;
    private readonly TimeSpan _delay;
    private CancellationTokenSource? _pending;

    public SelectionDebouncer(Func<string, CancellationToken, Task> refresh, TimeSpan? delay = null)
    {
        _refresh = refresh ?? throw new ArgumentNullException(nameof(refresh));
        _delay = delay ?? TimeSpan.FromMilliseconds(150);
    }

    public void Select(string? itemId)
    {
        _pending?.Cancel();
        _pending?.Dispose();
        var current = new CancellationTokenSource();
        _pending = current;
        _ = RunAsync(itemId ?? "", current.Token);
    }

    private async Task RunAsync(string itemId, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(_delay, cancellationToken).ConfigureAwait(true);
            if (cancellationToken.IsCancellationRequested || string.IsNullOrWhiteSpace(itemId)) return;
            await _refresh(itemId, cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer selection.
        }
        catch (Exception exception)
        {
            AlbionProfit.App.Capture.CaptureLog.WriteError(typeof(SelectionDebouncer), exception);
        }
    }
}
