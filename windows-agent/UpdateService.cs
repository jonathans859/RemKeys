using Microsoft.Extensions.Options;

namespace RemKeysAgent;

/// <summary>
/// Looks for a newer agent build, in the logon-task process that carries the
/// tray: a while after startup, then once a day. Finding one never installs it
/// — the tray offers it, and installing restarts the agent, which cuts off a
/// connected keyboard for a few seconds. That is the user's call to make.
///
/// Also picks up the outcome of an update that just finished, which the apply
/// step (running as LocalSystem, with no way to show anything) leaves on disk
/// a few seconds after this process starts.
/// </summary>
public sealed class UpdateService : BackgroundService
{
    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);

    private readonly RemKeysOptions _options;
    private readonly ILogger<UpdateService> _logger;
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private readonly object _gate = new();
    private UpdateManifest? _available;

    /// <summary>
    /// When to look for an update's result. The apply step starts this process
    /// first and writes the result only after watching it stay up for several
    /// seconds, so the file never exists yet when this process starts. The
    /// first look is late on purpose: the update's own progress window
    /// normally reports the result (it has the focus, which this process
    /// can't get), and this is the fallback for when it didn't, for example
    /// because the user closed it.
    /// </summary>
    private static readonly TimeSpan ResultFirstLook = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan ResultWatchTime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ResultPollInterval = TimeSpan.FromSeconds(2);

    private UpdateResult? _result;

    public UpdateService(IOptions<RemKeysOptions> options, ILogger<UpdateService> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// Raised when a check finds a build that wasn't known before. Raised on a
    /// pool thread; the tray marshals.
    /// </summary>
    public event Action<UpdateManifest>? Found;

    /// <summary>The newest build on offer, if it beats this one.</summary>
    public UpdateManifest? Available
    {
        get { lock (_gate) { return _available; } }
    }

    /// <summary>
    /// Raised once if an update that restarted this process left a result.
    /// Raised on a pool thread. The handler calls <see cref="TakeResult"/>.
    /// </summary>
    public event Action? ResultReady;

    /// <summary>
    /// The result of the update that just restarted this process, handed out
    /// once. The tray calls this when it starts and again on
    /// <see cref="ResultReady"/>, so the result is shown however the two
    /// threads race, and never twice.
    /// </summary>
    public UpdateResult? TakeResult() => Interlocked.Exchange(ref _result, null);

    /// <summary>This build's number, or null for a build that doesn't update (dev).</summary>
    public static int? CurrentBuild =>
        UpdateFeed.TryParseBuild(AgentVersion.Version, out var build) ? build : null;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(WatchForResultAsync(stoppingToken), CheckPeriodicallyAsync(stoppingToken));

    private async Task WatchForResultAsync(CancellationToken stoppingToken)
    {
        var installDir = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var deadline = DateTime.UtcNow + ResultWatchTime;
        var loggedStale = false;
        try
        {
            await Task.Delay(ResultFirstLook, stoppingToken);
            while (DateTime.UtcNow < deadline)
            {
                // Only a result about this very build counts: an update to it,
                // or a rollback back to it. Anything else is left over from an
                // earlier update (and deleted, if this process may); keep looking.
                var result = UpdateInstaller.TakeRecentResult(installDir);
                if (result is not null)
                {
                    var aboutThisBuild = (result.Succeeded ? result.ToVersion : result.FromVersion)
                        == AgentVersion.Version;
                    if (aboutThisBuild)
                    {
                        _logger.LogInformation("Last update {From} → {To}: {Outcome} {Message}",
                            result.FromVersion, result.ToVersion,
                            result.Succeeded ? "installed." : "rolled back.", result.Message);
                        Volatile.Write(ref _result, result);
                        ResultReady?.Invoke();
                        return;
                    }
                    if (!loggedStale)
                    {
                        _logger.LogInformation("Ignored a stale update result ({From} → {To}).",
                            result.FromVersion, result.ToVersion);
                        loggedStale = true;
                    }
                }
                await Task.Delay(ResultPollInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    private async Task CheckPeriodicallyAsync(CancellationToken stoppingToken)
    {
        if (CurrentBuild is null || !_options.CheckForUpdates) return;

        try
        {
            await Task.Delay(FirstCheckDelay, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await CheckAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // Offline, GitHub down, feed not published yet: none of it
                    // is worth more than a log line on an automatic check.
                    _logger.LogInformation("Update check failed: {Message}", ex.Message);
                }
                await Task.Delay(CheckInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    /// <summary>
    /// Fetch and verify the feed. Returns the manifest, newer or not, so a
    /// manual check can say "you're up to date (build N)". Throws on failure.
    /// </summary>
    public async Task<UpdateManifest> CheckAsync(CancellationToken cancellationToken)
    {
        await _checkGate.WaitAsync(cancellationToken);
        try
        {
            using var client = UpdateFeed.CreateClient();
            var manifest = await UpdateFeed.FetchAsync(client, UpdateFeed.FeedUrl(_options), cancellationToken);

            var newer = CurrentBuild is int current && manifest.Build > current;
            bool isNew;
            lock (_gate)
            {
                isNew = newer && _available?.Build != manifest.Build;
                _available = newer ? manifest : null;
            }

            // Every check, found or not, so the log shows the updater is alive
            // and what it last saw.
            _logger.LogInformation("Update check: the feed offers build {Build}; this is {Current}.",
                manifest.Build, AgentVersion.Version);

            if (isNew)
            {
                _logger.LogInformation("Update available: build {Build} (this is {Current}).",
                    manifest.Build, AgentVersion.Version);
                Found?.Invoke(manifest);
            }
            return manifest;
        }
        finally
        {
            _checkGate.Release();
        }
    }
}
