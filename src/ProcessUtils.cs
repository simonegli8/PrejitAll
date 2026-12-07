using System.Diagnostics;
using System.Text;

namespace EstrellasDeEsperanza.PrejitAll;

public static class ProcessUtils
{

    public static IEnumerable<string> Paths
    {
        get
        {
            string? proc, machine = "", user = "";
            string?[] sources;
            proc = System.Environment.GetEnvironmentVariable("PATH");
            if (DotnetInfo.IsWindows)
            {
                machine = System.Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine);
                user = System.Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User);
                var process = System.Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Process);
                sources = new string?[] {
                    System.Environment.GetFolderPath(System.Environment.SpecialFolder.System),
                    System.Environment.GetFolderPath(System.Environment.SpecialFolder.SystemX86),
                    process, machine, user };
            }
            else sources = new string?[] { proc };

            return sources
                .Where(path => path != null)
                .SelectMany(paths => paths!.Split(new char[] { Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries))
                .Where(path => path != null)
                .Select(path => path.Trim())
                .Distinct();
        }
    }

    public static string? Find(string cmd)
    {
        string? file = null;
        cmd = cmd.Trim('"');
        if (cmd.IndexOf(Path.DirectorySeparatorChar) >= 0)
        {
            if (File.Exists(cmd)) file = cmd;
        }
        else
        {
            if (DotnetInfo.IsWindows)
            {
                file = Paths
                      .SelectMany(p =>
                      {
                          var p1 = Path.Combine(p, cmd);
                          return new string[] { p1, p1 + ".exe" };
                      })
                      .FirstOrDefault(p => File.Exists(p));
            }
            else
            {
                file = Paths
                    .Select(p => Path.Combine(p, cmd))
                    .FirstOrDefault(p => File.Exists(p));
            }
        }
        return file;
    }

    /// <summary>
    /// Logs the memory and thread situation on Linux, to tell apart a real out of memory from hitting a thread/process limit
    /// (both show up as System.OutOfMemoryException in Thread.StartCore).
    /// </summary>
    static void LogResourceUsage()
    {
        try
        {
            if (DotnetInfo.IsWindows) return;
            string Read(string file) => File.Exists(file) ? File.ReadAllText(file).Trim() : "?";
            var mem = File.Exists("/proc/meminfo")
                ? string.Join(", ", File.ReadAllLines("/proc/meminfo")
                    .Where(l => l.StartsWith("MemTotal") || l.StartsWith("MemAvailable") || l.StartsWith("SwapFree"))
                    .Select(l => string.Join(" ", l.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))))
                : "?";
            Logger.LogWarning($"Resources: {mem}; loadavg (running/total threads): {Read("/proc/loadavg")}; threads-max: {Read("/proc/sys/kernel/threads-max")}; " +
                $"max_map_count: {Read("/proc/sys/vm/max_map_count")}; cgroup pids.max: {Read("/sys/fs/cgroup/pids.max")}, " +
                $"cgroup memory.max: {Read("/sys/fs/cgroup/memory.max")}");
        }
        catch { } // diagnostics only
    }

    public static async Task<string> RunProcessAsync(
        string path,
        string args = "",
        Dictionary<string, string>? envVars = null,
        string? workingDir = null,
        bool verbose = true,
        TimeSpan? timeout = null)
    {
        var sb = new StringBuilder();
        if (verbose)
            Logger.LogDebug($"{path} {args}");

        Process? process = null;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var processStartInfo = new ProcessStartInfo
            {
                FileName = Find(path),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                RedirectStandardInput = true,
                Arguments = args,
            };

            if (workingDir != null)
                processStartInfo.WorkingDirectory = workingDir;

            if (envVars != null)
            {
                foreach (var envVar in envVars)
                    processStartInfo.EnvironmentVariables[envVar.Key] = envVar.Value;
            }

            process = Process.Start(processStartInfo)!;
            int killScheduled = 0;
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                // Every stderr line is logged, and a newline is sent to stdin.
                Logger.LogWarning($"{Path.GetFileName(path)} wrote to stderr after {stopwatch.Elapsed.TotalSeconds:F1}s: {e.Data}");
                Task.Run(async () =>
                {
                    await Task.Delay(300);
                    try { process.StandardInput.WriteLine(); }
                    catch { } // the process may have already exited or closed stdin
                });

                // crossgen2 does not exit after a fatal error (e.g. "Error: Read out of bounds." with a BadImageFormatException stack trace,
                // reproduced with CoreWCF.NetTcp.dll, even if stdin is closed or gets a newline), it would hang until the timeout.
                // So kill it on a fatal error, but not on other stderr output such as warnings.
                bool fatal = e.Data.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) ||
                    e.Data.Contains("Unhandled exception", StringComparison.OrdinalIgnoreCase);
                if (fatal && Interlocked.Exchange(ref killScheduled, 1) == 0)
                {
                    LogResourceUsage();
                    // Kill at once: a crossgen2 that survives its fatal error keeps all its worker threads and memory, and on a
                    // small machine that starves the calling process (System.OutOfMemoryException in Thread.StartCore).
                    // Stderr lines that are already in the pipe are still delivered after the kill.
                    try
                    {
                        if (!process.HasExited)
                        {
                            Logger.LogWarning($"Killing {Path.GetFileName(path)} after a fatal error, as it does not exit by itself.");
                            process.Kill(); // crossgen2 has no child processes, so no need to kill a tree (not available on netstandard2.0)
                        }
                    }
                    catch { } // already exited
                }
            };
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data == null) return;

                sb.AppendLine(e.Data);
                if (e.Data?.Contains("Emitting R2R") == true)
                {
                    if (verbose) Logger.LogDebug(e.Data);
                    Logger.LogSuccess("Successfully prejitted.");
                }
                else if (e.Data?.Contains("No input files are loadable") == true)
                {
                    if (verbose) Logger.LogDebug(e.Data);
                    Logger.LogWarning("Not a managed lib");
                }
                else if (verbose) Logger.LogDebug(e.Data);
            };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
#if NETCOREAPP
        if (timeout != null)
        {
            using var cts = new CancellationTokenSource((TimeSpan)timeout);
            await process.WaitForExitAsync(cts.Token);
        }
        else await process.WaitForExitAsync();
#else
            if (DotnetInfo.IsCore)
            {
                var type = typeof(Process);
                var waitForExitAsync = type.GetMethod("WaitForExitAsync");
                Task task;
                if (timeout != null)
                {
                    using var cts = new CancellationTokenSource((TimeSpan)timeout);
                    task = (Task)waitForExitAsync.Invoke(process, new object[] {cts });
                } else {
                    task = (Task)waitForExitAsync.Invoke(process, Array.Empty<object>());                
                }
                await task;
            } else  {
                 if (timeout != null)
                {
                    process.WaitForExit((int)((TimeSpan)timeout).TotalMilliseconds);
                } else {
                    process.WaitForExit();
                }
            }
#endif
        }
        catch (OperationCanceledException)
        {
            // The timeout elapsed: the process is killed below. Always log this, a hanging process is otherwise invisible.
            Logger.LogWarning($"Timed out after {stopwatch.Elapsed.TotalSeconds:F1}s (limit {timeout?.TotalSeconds:F0}s), killing: {Path.GetFileName(path)} {args}");
        }
        catch (Exception e)
        {
            Logger.LogError($"Error running {Path.GetFileName(path)} after {stopwatch.Elapsed.TotalSeconds:F1}s: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            if (process is { HasExited: false })
            {
                Logger.LogWarning($"Killing still running process {Path.GetFileName(path)} after {stopwatch.Elapsed.TotalSeconds:F1}s");
                process.Kill();
            }
        }
        return sb.ToString();
    }
}
