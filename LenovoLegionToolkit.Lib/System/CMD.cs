using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using LenovoLegionToolkit.Lib.Utils;

namespace LenovoLegionToolkit.Lib.System;

public static class CMD
{
    public static async Task<(int, string)> RunAsync(string file,
        string arguments,
        bool createNoWindow = true,
        bool waitForExit = true,
        Dictionary<string, string?>? environment = null,
        CancellationToken token = default,
        TimeSpan? timeout = null)
    {
        Log.Instance.Trace($"Running... [file={file}, argument={arguments}, createNoWindow={createNoWindow}, waitForExit={waitForExit}, environment=[{(environment is null ? string.Empty : string.Join(",", environment))}]");

        using var cmd = new Process();
        cmd.StartInfo.UseShellExecute = false;
        cmd.StartInfo.CreateNoWindow = createNoWindow;
        // Do not redirect for fire-and-forget runs: the process outlives this
        // method, and disposing our Process object must not close its pipes.
        var redirectOutput = createNoWindow && waitForExit;
        cmd.StartInfo.RedirectStandardOutput = redirectOutput;
        cmd.StartInfo.RedirectStandardError = redirectOutput;
        cmd.StartInfo.WindowStyle = createNoWindow ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal;
        cmd.StartInfo.FileName = file;
        if (!string.IsNullOrWhiteSpace(arguments))
            cmd.StartInfo.Arguments = arguments;

        if (environment is not null)
        {
            foreach (var (key, value) in environment)
                cmd.StartInfo.Environment[key] = value;
        }

        cmd.Start();

        if (!waitForExit)
        {
            Log.Instance.Trace($"Ran [file={file}, argument={arguments}, createNoWindow={createNoWindow}, waitForExit={waitForExit}, environment=[{(environment is null ? string.Empty : string.Join(",", environment))}]");

            return (-1, string.Empty);
        }

        using var timeoutCts = timeout is { } t && t > TimeSpan.Zero
            ? new CancellationTokenSource(t)
            : null;
        using var linkedCts = timeoutCts is null
            ? null
            : CancellationTokenSource.CreateLinkedTokenSource(token, timeoutCts.Token);

        var ct = linkedCts?.Token ?? token;

        // Drain output while the process is running. Otherwise a process writing
        // more than the pipe buffer would block forever waiting for us to read.
        var outputTask = redirectOutput ? cmd.StandardOutput.ReadToEndAsync(ct) : Task.FromResult(string.Empty);
        var errorTask = redirectOutput ? cmd.StandardError.ReadToEndAsync(ct) : Task.FromResult(string.Empty);

        try
        {
            await cmd.WaitForExitAsync(ct).ConfigureAwait(false);
            // A child process can inherit the redirected handles and keep the
            // pipes open after the root process exits. Keep this wait bounded by
            // the same timeout/cancellation token.
            await Task.WhenAll(outputTask, errorTask).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var rootExited = cmd.HasExited;

            TryKill(cmd);
            await DrainAsync(outputTask, errorTask).ConfigureAwait(false);

            if (timeoutCts?.IsCancellationRequested == true && !token.IsCancellationRequested)
            {
                Log.Instance.Trace($"Timed out, process killed. [file={file}, argument={arguments}, timeout={timeout}]");

                var message = rootExited
                    ? $"Process exited, but redirected output did not close within {timeout}. [file={file}]"
                    : $"Process did not exit within {timeout}. [file={file}]";
                throw new TimeoutException(message);
            }

            throw;
        }

        var exitCode = cmd.ExitCode;
        var output = await outputTask.ConfigureAwait(false);
        var error = await errorTask.ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(error))
            Log.Instance.Trace($"Process wrote to stderr. [file={file}, argument={arguments}, error={error.TrimEnd()}]");

        Log.Instance.Trace($"Ran [file={file}, argument={arguments}, createNoWindow={createNoWindow}, waitForExit={waitForExit}, exitCode={exitCode} output={output}]");

        return (exitCode, output);
    }

    private static void TryKill(Process process)
    {
        try
        {
            // Even if the root process already exited, try to tear down any
            // children that may still be holding the redirected pipes.
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // The process exited before we could kill the tree.
        }
        catch (Exception ex)
        {
            Log.Instance.Trace($"Failed to kill process.", ex);
        }
    }

    private static async Task DrainAsync(params Task<string>[] tasks)
    {
        try
        {
            // Do not let a misbehaving child process keep the automation
            // pipeline blocked after the process tree has been killed.
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch
        {
            // Ignore, the process was killed.
        }
    }
}
