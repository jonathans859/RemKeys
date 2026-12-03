using System.Diagnostics;
using System.IO.Compression;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace RemKeysAgent;

/// <summary>
/// Installs an update in two processes, neither of which is the agent being
/// replaced — a running exe cannot overwrite itself.
///
/// 1. <c>--stage-update</c>, started elevated from the tray (UAC). Fetches the
///    signed feed itself — it trusts nothing the unelevated tray could have
///    handed it — downloads and checks the zip, unpacks it into
///    <c>&lt;install&gt;\update\&lt;build&gt;</c>, and hands over to step 2.
/// 2. <c>--apply-update</c>: the <b>new</b> exe, run from that staging folder as
///    LocalSystem by a one-shot scheduled task. Stops everything, swaps the
///    files, starts everything again, and puts the old files back if the new
///    build doesn't stay up.
///
/// Step 2 is a scheduled task rather than a child process on purpose. It has to
/// end the logon task the tray belongs to, and a child of that task can be
/// taken down with it; a task of its own belongs to nobody. Being LocalSystem
/// also lets it restart the lock-screen service and the user's logon task alike.
///
/// LocalSystem can't show the user anything (session 0), so the outcome is
/// written to <c>update\last-result.json</c>, and the tray that comes back —
/// the new one, or the old one after a rollback — reads it out.
///
/// Staging lives inside the install folder, not in %TEMP%: what is staged is
/// later run as LocalSystem, so it must sit somewhere only as writable as the
/// exe it replaces. Anyone who can write there can already replace the agent.
/// </summary>
public static class UpdateInstaller
{
    public const string UpdateFolderName = "update";
    public const string ApplyTaskName = "RemKeysAgentUpdate";
    private const string ResultFileName = "last-result.json";
    private const string BackupFolderName = "backup";
    private const string ExeName = "RemKeysAgent.exe";

    /// <summary>Hand-edited settings survive an update; the package's copy is only
    /// used when there is none.</summary>
    private static readonly string[] KeepExisting = { "appsettings.json" };

    public static string UpdateRoot(string installDir) => Path.Combine(installDir, UpdateFolderName);

    public static string ResultPath(string installDir) => Path.Combine(UpdateRoot(installDir), ResultFileName);

    // ---- Step 1: stage (elevated, in the user's session) ------------------

    public static int Stage()
    {
        var installDir = TrimDir(AppContext.BaseDirectory);
        var options = LoadOptions(installDir);
        var log = CreateLogger(installDir, options, "update");

        if (!UpdateFeed.TryParseBuild(AgentVersion.Version, out var currentBuild))
        {
            Ui.Info("RemKeys", $"This is a development build ({AgentVersion.Version}), which does not update itself.");
            return 1;
        }

        // Up at once, while this process still has the focus the user's click
        // gave it; everything below reports through it.
        using var window = new UpdateProgressWindow(
            "Downloading the RemKeys agent update. This takes a few seconds.");

        UpdateManifest manifest;
        string stagedExe;
        try
        {
            using var client = UpdateFeed.CreateClient();
            manifest = UpdateFeed.FetchAsync(client, UpdateFeed.FeedUrl(options), CancellationToken.None)
                .GetAwaiter().GetResult();

            if (manifest.Build <= currentBuild)
            {
                log.LogInformation("Stage: feed offers build {Build}, this is {Current}; nothing to do.",
                    manifest.Build, currentBuild);
                window.ShowResult($"You already have the newest RemKeys agent (build {currentBuild}).", isError: false);
                return 0;
            }

            log.LogInformation("Stage: downloading build {Build} from {Url}.", manifest.Build, manifest.Url);

            var root = UpdateRoot(installDir);
            Directory.CreateDirectory(root);
            ClearStaging(root);

            var zip = Path.Combine(root, $"{UpdateFeed.ProductName}-{manifest.Build}.zip");
            UpdateFeed.DownloadAsync(client, manifest, zip, CancellationToken.None).GetAwaiter().GetResult();

            var staged = Path.Combine(root, manifest.Build.ToString());
            ZipFile.ExtractToDirectory(zip, staged);
            File.Delete(zip);

            stagedExe = Path.Combine(staged, ExeName);
            if (!File.Exists(stagedExe))
            {
                throw new UpdateException($"The package has no {ExeName} at its top level.");
            }

            // The manifest is signed but the zip's contents were built by the
            // same job; a mismatch means a broken pipeline, not an attack.
            var stagedVersion = FileVersionInfo.GetVersionInfo(stagedExe).ProductVersion ?? string.Empty;
            var plus = stagedVersion.IndexOf('+');
            if (plus >= 0) stagedVersion = stagedVersion[..plus];
            if (stagedVersion != manifest.Version)
            {
                throw new UpdateException(
                    $"The package says it is {stagedVersion}, but the manifest says {manifest.Version}.");
            }
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Stage failed.");
            window.ShowResult(
                "The update could not be downloaded, so nothing was changed.\r\n\r\n" + Describe(ex), isError: true);
            return 1;
        }

        // The new build's progress window takes over before the update starts.
        // It runs from the staging folder, so it outlives this process and
        // every agent process the update stops. It is allowed to take the
        // focus from this window, and this window waits for it to be up.
        Process? progress = null;
        try
        {
            var start = new ProcessStartInfo(stagedExe) { UseShellExecute = false };
            start.ArgumentList.Add("--update-progress");
            start.ArgumentList.Add("--install-dir");
            start.ArgumentList.Add(installDir);
            progress = Process.Start(start);
            if (progress is not null)
            {
                UpdateProgressWindow.AllowFocus(progress.Id);
                progress.WaitForInputIdle(10_000);
            }
        }
        catch (Exception ex)
        {
            // The update works without it; the tray reports the result instead.
            log.LogWarning("Stage: the progress window did not start: {Message}", ex.Message);
        }

        var registered = RegisterAndStartApplyTask(stagedExe, installDir, out var output);
        if (!registered)
        {
            log.LogError("Stage: could not start the update task: {Output}", output);
            try { progress?.Kill(); } catch { /* already gone */ }
            window.ShowResult(
                "The update was downloaded but could not be started, so nothing was changed.\r\n\r\n" + output,
                isError: true);
            return 1;
        }

        log.LogInformation("Stage: build {Build} handed to the {Task} task.", manifest.Build, ApplyTaskName);
        return 0;
    }

    /// <summary>
    /// Old staging folders and a leftover backup from a finished update. The
    /// backup is only ever needed during the apply step that made it.
    /// </summary>
    private static void ClearStaging(string root)
    {
        foreach (var dir in Directory.GetDirectories(root))
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* still in use; next time */ }
        }
        foreach (var file in Directory.GetFiles(root, "*.zip"))
        {
            try { File.Delete(file); } catch { /* next time */ }
        }
    }

    /// <summary>
    /// A one-shot task, run as LocalSystem, with no trigger: it only ever runs
    /// when started here. PowerShell rather than schtasks, because only the
    /// task cmdlets can lift the "don't start on battery" default — which would
    /// otherwise make an update on a laptop silently do nothing.
    /// </summary>
    private static bool RegisterAndStartApplyTask(string stagedExe, string installDir, out string output)
    {
        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";

        var arguments = $"--apply-update --install-dir \"{installDir}\"";
        var script = string.Join("\n", new[]
        {
            "$ErrorActionPreference = 'Stop'",
            $"$a = New-ScheduledTaskAction -Execute {Quote(stagedExe)} -Argument {Quote(arguments)}",
            "$p = New-ScheduledTaskPrincipal -UserId 'NT AUTHORITY\\SYSTEM' -LogonType ServiceAccount -RunLevel Highest",
            "$s = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries " +
                "-ExecutionTimeLimit (New-TimeSpan -Minutes 15)",
            $"Register-ScheduledTask -TaskName {Quote(ApplyTaskName)} -Action $a -Principal $p -Settings $s -Force | Out-Null",
            $"Start-ScheduledTask -TaskName {Quote(ApplyTaskName)}",
        });

        // -EncodedCommand sidesteps every layer of quoting between here and
        // PowerShell's parser; install paths with spaces or quotes survive.
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var result = ServiceSetup.Run("powershell", "-NoProfile", "-NonInteractive", "-EncodedCommand", encoded);
        output = result.Output;
        return result.ExitCode == 0;
    }

    // ---- Step 2: apply (LocalSystem, run from the staging folder) ---------

    public static int Apply(AgentMode mode)
    {
        var installDir = TrimDir(mode.InstallDir);
        var sourceDir = TrimDir(AppContext.BaseDirectory);
        var options = LoadOptions(installDir);
        var log = CreateLogger(installDir, options, "update");
        var installExe = Path.Combine(installDir, ExeName);
        var toVersion = AgentVersion.Version;

        if (installDir.Length == 0 || !File.Exists(installExe)
            || string.Equals(installDir, sourceDir, StringComparison.OrdinalIgnoreCase))
        {
            log.LogError("Apply: no agent at \"{Dir}\" to update (running from \"{Source}\").", installDir, sourceDir);
            return 1;
        }

        var fromVersion = FileVersionInfo.GetVersionInfo(installExe).ProductVersion ?? "unknown";
        var plus = fromVersion.IndexOf('+');
        if (plus >= 0) fromVersion = fromVersion[..plus];

        log.LogInformation("Apply: {From} → {To} in \"{Dir}\".", fromVersion, toVersion, installDir);

        // A result from an earlier update that nobody read must not be what the
        // restarted tray finds first: it would report the wrong build.
        try { File.Delete(ResultPath(installDir)); } catch { /* the tray's version check covers it */ }

        var serviceInstalled = ServiceSetup.IsInstalled();
        var backupDir = Path.Combine(UpdateRoot(installDir), BackupFolderName);
        var copied = new List<(string Relative, bool HadOriginal)>();

        StopEverything(serviceInstalled, installExe, log);

        string? failure = null;
        try
        {
            if (Directory.Exists(backupDir)) Directory.Delete(backupDir, recursive: true);
            CopyPackage(sourceDir, installDir, backupDir, copied);
            log.LogInformation("Apply: replaced {Count} files.", copied.Count);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Apply: copying the new files failed.");
            failure = "The new files could not be copied into place: " + ex.Message;
        }

        if (failure is null)
        {
            StartEverything(serviceInstalled, log);
            if (!WaitHealthy(serviceInstalled, installExe, log, out var why))
            {
                failure = why;
            }
        }

        if (failure is not null)
        {
            log.LogWarning("Apply: rolling back to {From}: {Why}", fromVersion, failure);
            StopEverything(serviceInstalled, installExe, log);
            Restore(installDir, backupDir, copied, log);
            StartEverything(serviceInstalled, log);
            WriteResult(installDir, new UpdateResult
            {
                Succeeded = false,
                FromVersion = fromVersion,
                ToVersion = toVersion,
                Message = failure,
                Finished = DateTimeOffset.Now,
            }, log);
        }
        else
        {
            try { Directory.Delete(backupDir, recursive: true); } catch { /* next update clears it */ }
            WriteResult(installDir, new UpdateResult
            {
                Succeeded = true,
                FromVersion = fromVersion,
                ToVersion = toVersion,
                Message = string.Empty,
                Finished = DateTimeOffset.Now,
            }, log);
            log.LogInformation("Apply: now running {To}.", toVersion);
        }

        // Last, and best effort: the task is running this very process. Its
        // staging folder (this exe's) is cleared by the next stage.
        ServiceSetup.Run("schtasks", "/Delete", "/TN", ApplyTaskName, "/F");
        return failure is null ? 0 : 1;
    }

    /// <summary>
    /// Stop the service (its helpers leave with it), end the logon task, and
    /// make sure no copy of the installed exe is still running — a file in use
    /// cannot be moved, and a survivor would hold the single-instance mutex the
    /// new build needs.
    /// </summary>
    private static void StopEverything(bool serviceInstalled, string installExe, ILogger log)
    {
        if (serviceInstalled)
        {
            try
            {
                using var controller = new ServiceController(ServiceSetup.ServiceName);
                if (controller.Status != ServiceControllerStatus.Stopped)
                {
                    controller.Stop();
                    controller.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                }
            }
            catch (Exception ex)
            {
                log.LogWarning("Apply: stopping the service: {Message}", ex.Message);
            }
        }

        ServiceSetup.Run("schtasks", "/End", "/TN", ServiceSetup.TaskName);

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            var running = FindInstalled(installExe);
            if (running.Count == 0) return;

            if (DateTime.UtcNow >= deadline)
            {
                foreach (var process in running)
                {
                    log.LogWarning("Apply: killing agent process {Pid} that did not exit.", process.Id);
                    try { process.Kill(entireProcessTree: true); process.WaitForExit(5000); } catch { /* gone */ }
                }
                foreach (var process in running) process.Dispose();
                return;
            }

            foreach (var process in running) process.Dispose();
            Thread.Sleep(250);
        }
    }

    private static void StartEverything(bool serviceInstalled, ILogger log)
    {
        if (serviceInstalled)
        {
            try
            {
                using var controller = new ServiceController(ServiceSetup.ServiceName);
                controller.Start();
                controller.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            }
            catch (Exception ex)
            {
                log.LogWarning("Apply: starting the service: {Message}", ex.Message);
            }
        }

        // In both modes the logon task carries the tray; in standalone mode it
        // is the agent itself.
        var run = ServiceSetup.Run("schtasks", "/Run", "/TN", ServiceSetup.TaskName);
        if (run.ExitCode != 0)
        {
            log.LogWarning("Apply: starting the logon task: {Output}", run.Output);
        }
    }

    /// <summary>
    /// "Healthy" is deliberately simple: the process that does the work came up
    /// and is still up a few seconds later. A build that crashes at startup, or
    /// can't load its own files, fails that — which is what a bad update
    /// mostly looks like.
    /// </summary>
    private static bool WaitHealthy(bool serviceInstalled, string installExe, ILogger log, out string why)
    {
        why = string.Empty;
        if (serviceInstalled)
        {
            Thread.Sleep(TimeSpan.FromSeconds(8));
            try
            {
                using var controller = new ServiceController(ServiceSetup.ServiceName);
                if (controller.Status == ServiceControllerStatus.Running) return true;
                why = $"The lock screen service did not stay running (it is {controller.Status}).";
            }
            catch (Exception ex)
            {
                why = "The lock screen service could not be checked: " + ex.Message;
            }
            return false;
        }

        // The task may still count the old instance as running for a moment
        // and ignore one /Run, so ask once more before giving up.
        if (!WaitForProcess(installExe, TimeSpan.FromSeconds(10)))
        {
            log.LogInformation("Apply: no agent process yet; starting the logon task again.");
            ServiceSetup.Run("schtasks", "/Run", "/TN", ServiceSetup.TaskName);
            if (!WaitForProcess(installExe, TimeSpan.FromSeconds(10)))
            {
                why = "The new agent did not start.";
                return false;
            }
        }

        Thread.Sleep(TimeSpan.FromSeconds(6));
        var running = FindInstalled(installExe);
        var alive = running.Count > 0;
        foreach (var process in running) process.Dispose();
        if (!alive) why = "The new agent started and then stopped.";
        return alive;
    }

    private static bool WaitForProcess(string installExe, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var running = FindInstalled(installExe);
            var found = running.Count > 0;
            foreach (var process in running) process.Dispose();
            if (found) return true;
            Thread.Sleep(500);
        }
        return false;
    }

    /// <summary>
    /// Agent processes started from the install folder. Matched by full path,
    /// not by name: this process is a RemKeysAgent.exe too.
    /// </summary>
    private static List<Process> FindInstalled(string installExe)
    {
        var found = new List<Process>();
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExeName)))
        {
            string? path = null;
            try
            {
                if (process.Id != Environment.ProcessId) path = process.MainModule?.FileName;
            }
            catch
            {
                // Exited, or not ours to inspect.
            }

            if (path is not null && string.Equals(path, installExe, StringComparison.OrdinalIgnoreCase))
            {
                found.Add(process);
            }
            else
            {
                process.Dispose();
            }
        }
        return found;
    }

    /// <summary>
    /// Every file of the package goes over its counterpart, which is moved to
    /// the backup first, so <see cref="Restore"/> can undo exactly what was
    /// done. Files only the old build had are left alone: the new build's
    /// deps.json decides what loads, and deleting them would make the rollback
    /// harder for nothing. Logs and settings are never in the package's way.
    /// </summary>
    private static void CopyPackage(string sourceDir, string installDir, string backupDir,
        List<(string Relative, bool HadOriginal)> copied)
    {
        foreach (var source in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceDir, source);
            var target = Path.Combine(installDir, relative);

            if (KeepExisting.Contains(relative, StringComparer.OrdinalIgnoreCase) && File.Exists(target)) continue;

            var hadOriginal = File.Exists(target);
            if (hadOriginal)
            {
                var backup = Path.Combine(backupDir, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Move(target, backup);
            }

            // Recorded before the copy: a half-copied file must be removed on
            // rollback too.
            copied.Add((relative, hadOriginal));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target, overwrite: true);
        }
    }

    private static void Restore(string installDir, string backupDir,
        List<(string Relative, bool HadOriginal)> copied, ILogger log)
    {
        for (var i = copied.Count - 1; i >= 0; i--)
        {
            var (relative, hadOriginal) = copied[i];
            var target = Path.Combine(installDir, relative);
            try
            {
                if (File.Exists(target)) File.Delete(target);
                if (hadOriginal) File.Move(Path.Combine(backupDir, relative), target);
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Apply: could not restore {File}.", relative);
            }
        }
        log.LogInformation("Apply: restored {Count} files.", copied.Count);
    }

    // ---- Progress (the new build, from the staging folder) ---------------

    private static readonly TimeSpan ProgressTimeout = TimeSpan.FromMinutes(4);

    /// <summary>
    /// Hold the focus while the apply task works, then say how it went. The
    /// result it waits for is the one about this build: written after an
    /// update to it, or after a rollback from it. If the user closes the
    /// window first, the result stays on disk for the restarted tray instead.
    /// </summary>
    public static int Progress(AgentMode mode)
    {
        var installDir = TrimDir(mode.InstallDir);
        var options = LoadOptions(installDir);
        var target = AgentVersion.Version;

        var restarts = ServiceSetup.IsInstalled()
            ? "The agent and lock screen support restart"
            : "The agent restarts";
        using var window = new UpdateProgressWindow(
            $"Installing RemKeys agent {target}.\r\n\r\n" +
            $"{restarts}, so the tray icon disappears and a connected keyboard is cut off for a few " +
            "seconds. This window tells you when it is done.");

        var deadline = DateTime.UtcNow + ProgressTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (window.ClosedByUser) return 0;

            var result = ReadResult(installDir);
            if (result is not null && result.ToVersion == target)
            {
                try { File.Delete(ResultPath(installDir)); } catch { /* the tray's version check covers it */ }
                window.ShowResult(DescribeResult(result, options, installDir), isError: !result.Succeeded);
                return result.Succeeded ? 0 : 1;
            }
            Thread.Sleep(500);
        }

        window.ShowResult(
            "The update has not reported back after four minutes, so it is not known whether it worked.\r\n\r\n" +
            "Details are in the log: " + FileLoggerProvider.CurrentPath(options.LogDirectory, installDir),
            isError: true);
        return 1;
    }

    /// <summary>The words for an update's outcome, the same wherever it is shown.</summary>
    public static string DescribeResult(UpdateResult result, RemKeysOptions options, string installDir) =>
        result.Succeeded
            ? $"The RemKeys agent was updated to {result.ToVersion}."
            : $"The RemKeys agent could not be updated to {result.ToVersion}, so {result.FromVersion} was " +
              "put back and is running.\r\n\r\n" + result.Message + "\r\n\r\n" +
              "Details are in the log: " + FileLoggerProvider.CurrentPath(options.LogDirectory, installDir);

    // ---- Result --------------------------------------------------------

    private static void WriteResult(string installDir, UpdateResult result, ILogger log)
    {
        try
        {
            var path = ResultPath(installDir);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Written aside and moved into place, so a reader polling for it
            // never sees half a file.
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(result));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Apply: could not write the result file.");
        }
    }

    /// <summary>
    /// The outcome of the last update, if it finished recently. Deleted once
    /// read; where the tray may not delete it (an unelevated tray and a
    /// protected install folder), the age limit keeps it from being shown at
    /// every sign-in.
    /// </summary>
    public static UpdateResult? TakeRecentResult(string installDir)
    {
        var path = ResultPath(installDir);
        if (!File.Exists(path)) return null;
        var result = ReadResult(installDir);
        try { File.Delete(path); } catch { /* the age limit covers it */ }
        if (result is null || DateTimeOffset.Now - result.Finished > TimeSpan.FromMinutes(30)) return null;
        return result;
    }

    /// <summary>The result file as it is, without deleting it, or null.</summary>
    private static UpdateResult? ReadResult(string installDir)
    {
        try
        {
            var path = ResultPath(installDir);
            return File.Exists(path) ? JsonSerializer.Deserialize<UpdateResult>(File.ReadAllText(path)) : null;
        }
        catch
        {
            // Absent, or caught half-written; the next look gets it.
            return null;
        }
    }

    // ---- Shared ----------------------------------------------------------

    /// <summary>
    /// The one-shot verbs run without a host, so they read appsettings.json
    /// themselves — from the install folder, which for the apply step is not
    /// the folder its own exe is in.
    /// </summary>
    public static RemKeysOptions LoadOptions(string directory)
    {
        var options = new RemKeysOptions();
        try
        {
            var configuration = new ConfigurationBuilder()
                .SetBasePath(directory)
                .AddJsonFile("appsettings.json", optional: true)
                .Build();
            configuration.GetSection(RemKeysOptions.LegacySectionName).Bind(options);
            configuration.GetSection(RemKeysOptions.SectionName).Bind(options);
        }
        catch
        {
            // Defaults are fine for an update.
        }
        return options;
    }

    private static ILogger CreateLogger(string installDir, RemKeysOptions options, string tag) =>
        new FileLoggerProvider(options.LogDirectory, tag, installDir).CreateLogger("Updater");

    private static string TrimDir(string path) =>
        string.IsNullOrWhiteSpace(path) ? string.Empty : Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static string Describe(Exception ex) => ex switch
    {
        UpdateException => ex.Message,
        HttpRequestException http => "The download failed: " + http.Message,
        TaskCanceledException => "The download timed out.",
        _ => ex.Message,
    };
}

/// <summary>What the apply step leaves behind for the tray to report.</summary>
public sealed class UpdateResult
{
    public bool Succeeded { get; set; }
    public string FromVersion { get; set; } = string.Empty;
    public string ToVersion { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public DateTimeOffset Finished { get; set; }
}
