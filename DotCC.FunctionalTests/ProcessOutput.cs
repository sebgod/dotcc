#nullable enable

using System.Diagnostics;

namespace DotCC.FunctionalTests;

/// <summary>Reads what an oracle's process prints.</summary>
internal static class ProcessOutput
{
    /// <summary>Everything <paramref name="process"/> writes to its redirected stdout and stderr, once it has exited. The two are
    /// read at the same time: a pipe holds a few KB (4 on Windows), so a process with more than that to say on the stream
    /// nobody reads yet would wait for the reader, which waits for it to close the other one.</summary>
    public static (string Stdout, string Stderr) ReadToExit(this Process process)
    {
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (stdout, stderr.GetAwaiter().GetResult());
    }
}
