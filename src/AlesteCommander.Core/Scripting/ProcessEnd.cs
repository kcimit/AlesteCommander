using System.Diagnostics;

namespace AlesteCommander.Core.Scripting;

public static class ProcessEnd
{
    private const int LastOutput = 500;

    /// <summary>
    /// Waits until a process has ended and its last output has arrived. Programs that it has started inherit its output and may
    /// keep that open for hours, which Process.WaitForExitAsync would wait for.
    /// </summary>
    public static async Task WaitAsync(Process process, CancellationToken ct = default)
    {
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        process.Exited += (_, _) => ended.TrySetResult();
        process.EnableRaisingEvents = true;
        if (process.HasExited) ended.TrySetResult();
        await ended.Task.WaitAsync(ct).ConfigureAwait(false);
        await Task.WhenAny(process.WaitForExitAsync(ct), Task.Delay(LastOutput, ct)).ConfigureAwait(false);
    }
}
