namespace AlbionProfit.Tests;

/// <summary>
/// Advances a fake clock until a task settles. A real short delay between steps gives
/// async continuations time to register their next fake-time wait; Task.Yield alone can
/// outrun them and leave a task blocked on a delay nobody advances.
/// </summary>
internal static class FakeTimePump
{
    public static async Task AwaitAsync(Task task, FakeTimeSource time, TimeSpan step, int maxSteps = 200)
    {
        for (var i = 0; i < maxSteps && !task.IsCompleted; i++)
        {
            time.Advance(step);
            await Task.Delay(5).ConfigureAwait(false);
        }
        if (!task.IsCompleted)
            throw new InvalidOperationException($"Task did not complete after {maxSteps} clock steps.");
        await task.ConfigureAwait(false);
    }
}
