namespace Boxy.Web.Extensions;

public static class PeriodicTimerExtensions
{
    /// <summary>Waits for the next tick; false once the app is shutting down.</summary>
    public static async Task<bool> WaitAsync(this PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
