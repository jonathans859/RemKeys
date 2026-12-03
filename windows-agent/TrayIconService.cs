using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Extensions.Options;

namespace RemKeysAgent;

/// <summary>
/// System-tray presence for the otherwise windowless agent: an icon whose
/// tooltip and context menu carry the live status (waiting / connected /
/// port busy, plus a "not elevated" marker), an item that switches lock-screen
/// support on or off, and an Exit item that stops the agent cleanly. The
/// tooltip text is what a screen reader announces when navigating the tray, so
/// it is the accessible status channel — full sentences, no icon-only state.
///
/// Runs in standalone mode and in the Default-desktop helper; which of those
/// it is only shows through <see cref="ITrayHost"/>.
/// </summary>
public sealed class TrayIconService : IHostedService
{
    private readonly AgentStatus _status;
    private readonly ITrayHost _host;
    private readonly RemKeysOptions _options;
    private readonly UpdateService _updates;
    private readonly ILogger<TrayIconService> _logger;

    private Thread? _uiThread;
    private Control? _marshal;           // handle-owning control to hop onto the UI thread
    private NotifyIcon? _icon;
    private ToolStripMenuItem? _statusItem;
    private ToolStripMenuItem? _installUpdateItem;
    private volatile bool _manualCheckRunning;
    private nint _iconHandle;

    public TrayIconService(
        AgentStatus status,
        ITrayHost host,
        IOptions<RemKeysOptions> options,
        UpdateService updates,
        ILogger<TrayIconService> logger)
    {
        _status = status;
        _host = host;
        _options = options.Value;
        _updates = updates;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _uiThread = new Thread(RunTray)
        {
            Name = "TrayIcon",
            IsBackground = true,
        };
        _uiThread.SetApartmentState(ApartmentState.STA);
        _uiThread.Start();
        return Task.CompletedTask;
    }

    private void RunTray()
    {
        try
        {
            var marshal = new Control();
            _ = marshal.Handle; // force handle creation so BeginInvoke works

            _statusItem = new ToolStripMenuItem(_status.Description) { Enabled = false };
            var menu = new ContextMenuStrip();
            menu.Items.Add(_statusItem);
            menu.Items.Add(new ToolStripMenuItem(_host.ModeLine) { Enabled = false });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(_host.ToggleLabel, null, (_, _) => SafeInvoke(_host.Toggle));
            AddPeerMenu(menu);
            menu.Items.Add(new ToolStripSeparator());
            // Hidden until a check finds something. A hidden item is out of the
            // accessibility tree too, so a screen reader never meets a dead one.
            _installUpdateItem = new ToolStripMenuItem("Install update…", null, (_, _) => SafeInvoke(() =>
            {
                if (_updates.Available is { } manifest) ConfirmAndInstall(manifest);
            }))
            { Visible = false };
            menu.Items.Add(_installUpdateItem);
            menu.Items.Add("Check for updates…", null, (_, _) => SafeInvoke(CheckForUpdatesNow));
            menu.Items.Add("About RemKeys agent…", null, (_, _) => SafeInvoke(ShowAbout));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit RemKeys agent…", null, (_, _) => SafeInvoke(ConfirmAndExit));

            _icon = new NotifyIcon
            {
                Icon = CreateIcon(out _iconHandle),
                ContextMenuStrip = menu,
                Visible = true,
            };

            _marshal = marshal;
            _status.Changed += OnStatusChanged;
            _updates.Found += OnUpdateFound;
            _updates.ResultReady += OnUpdateResultReady;
            UpdateTexts();
            if (_updates.Available is { } known) ShowAvailable(known);
            ReportLastUpdate();

            Application.Run();
        }
        catch (Exception ex)
        {
            // The tray is a convenience — its death must never take the
            // keystroke service down with it.
            _logger.LogError(ex, "Tray icon thread failed; agent continues without a tray icon.");
        }
    }

    /// <summary>
    /// The "who may type at the lock screen" submenu — present only in
    /// lock-screen mode, since that is the only mode with a peer policy at all.
    ///
    /// The setting in force is the submenu's own label rather than a line
    /// inside it, so a screen reader announces it in passing and only someone
    /// who wants to change it has to open the submenu. The three choices are
    /// checkable items: a radio group is what this is, and NVDA reads the
    /// checked one without any extra wording.
    /// </summary>
    private void AddPeerMenu(ContextMenuStrip menu)
    {
        var peers = _host.Peers;
        if (peers is null) return;

        var submenu = new ToolStripMenuItem(peers.SummaryLine);
        foreach (var (value, label, inForce) in peers.Choices)
        {
            submenu.DropDownItems.Add(new ToolStripMenuItem(
                label, null, (_, _) => SafeInvoke(() => peers.Choose(value)))
            {
                Checked = inForce,
                Enabled = peers.CanChange,
            });
        }

        if (!peers.CanChange)
        {
            // A pinned AllowedRemoteIP overrides the scale entirely. Say so
            // rather than offering a choice that would change nothing.
            submenu.DropDownItems.Add(new ToolStripMenuItem(
                "Set by AllowedRemoteIP in appsettings.json") { Enabled = false });
        }

        menu.Items.Add(submenu);
    }

    /// <summary>
    /// A menu handler that throws would take down the tray thread and, with
    /// it, the only status channel a screen reader has.
    /// </summary>
    private void SafeInvoke(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "A tray menu action failed.");
        }
    }

    /// <summary>
    /// Exit asks first, and asks for the word "exit" rather than for a button
    /// press — see <see cref="ConfirmExitDialog"/> for why this one item earns
    /// that much friction. Cancelling leaves everything running, so there is
    /// nothing to undo on that path.
    /// </summary>
    private void ConfirmAndExit()
    {
        if (!ConfirmExitDialog.Confirmed(_host.ExitConsequence)) return;
        _host.Exit();
    }

    /// <summary>
    /// Everything you would otherwise have to dig out of a log file to answer
    /// "which build is this and what is it doing": the version and the commit
    /// it came from, which mode it is in, whether it is elevated (the failure
    /// that is otherwise completely silent), the port, and where the log is.
    ///
    /// A plain MessageBox on purpose — a screen reader reads its whole body on
    /// open, and Ctrl+C copies the text, which is exactly what is wanted when
    /// reporting something. It runs on the tray's own STA thread, so the menu
    /// is already gone by the time it appears.
    /// </summary>
    private void ShowAbout()
    {
        var elevation = _status.IsElevated
            ? "elevated (keystrokes reach elevated and screen-reader windows)"
            : "NOT elevated — keystrokes will not reach elevated or screen-reader windows";

        var text = string.Join(Environment.NewLine, new[]
        {
            "RemKeys agent",
            "Version " + AgentVersion.Display,
            "",
            _host.ModeLine,
            _host.Peers?.SummaryLine ?? PinnedOrOpenLine(),
            "Running as: " + elevation,
            "Listening port: " + _options.ListenPort,
            "Status: " + _status.Description,
            "",
            "Program: " + (Environment.ProcessPath ?? "unknown"),
            "Log file: " + FileLoggerProvider.CurrentPath(_options.LogDirectory),
        });

        MessageBox.Show(text, "About RemKeys agent", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>
    /// Who may connect, for a mode that has no policy scale — the in-session
    /// agent, which accepts anyone who can reach the port because it can only
    /// type what the signed-in user could type anyway. `AllowedRemoteIP` is the
    /// one thing that still narrows it there, so say so when it is set rather
    /// than claiming the door is open.
    /// </summary>
    private string PinnedOrOpenLine()
    {
        var pinned = _options.AllowedRemoteIP.Trim();
        return pinned.Length > 0
            ? "Accepts connections from: only " + pinned
            : "Accepts connections from: any address that can reach the port";
    }

    // ---- Updates ---------------------------------------------------------

    /// <summary>Run <paramref name="action"/> on the tray thread.</summary>
    private void Post(Action action)
    {
        var marshal = _marshal;
        if (marshal is null || !marshal.IsHandleCreated) return;
        try
        {
            marshal.BeginInvoke(() => SafeInvoke(action));
        }
        catch (Exception)
        {
            // Shutting down.
        }
    }

    /// <summary>
    /// An automatic check found a build. It shows in the menu and as a
    /// notification — which Windows shows as a toast and a screen reader reads
    /// out — so nobody has to open the menu to find out. A manual check
    /// answers in its own dialog instead.
    /// </summary>
    private void OnUpdateFound(UpdateManifest manifest) => Post(() =>
    {
        ShowAvailable(manifest);
        if (_manualCheckRunning) return;
        _icon?.ShowBalloonTip(10_000, "RemKeys agent update",
            $"Build {manifest.Build} is available. To install it, choose \"Install update\" in the RemKeys tray menu.",
            ToolTipIcon.Info);
    });

    private void ShowAvailable(UpdateManifest manifest)
    {
        if (_installUpdateItem is null) return;
        _installUpdateItem.Text = $"Install update (build {manifest.Build})…";
        _installUpdateItem.Visible = true;
    }

    private void CheckForUpdatesNow()
    {
        if (UpdateService.CurrentBuild is not int current)
        {
            MessageBox.Show(
                $"This is a development build ({AgentVersion.Version}), which does not update itself.\r\n\r\n" +
                "Install a build from the RemKeys GitHub releases to get updates.",
                "RemKeys", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        _manualCheckRunning = true;
        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var manifest = await _updates.CheckAsync(timeout.Token);
                Post(() =>
                {
                    _manualCheckRunning = false;
                    if (manifest.Build > current)
                    {
                        ConfirmAndInstall(manifest);
                    }
                    else
                    {
                        MessageBox.Show($"You have the newest RemKeys agent (build {current}).",
                            "RemKeys", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                });
            }
            catch (Exception ex)
            {
                _logger.LogInformation("Manual update check failed: {Message}", ex.Message);
                Post(() =>
                {
                    _manualCheckRunning = false;
                    MessageBox.Show("Could not check for updates.\r\n\r\n" +
                        (ex is OperationCanceledException ? "The check timed out." : ex.Message),
                        "RemKeys", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                });
            }
        });
    }

    /// <summary>
    /// Say what installing costs before doing it: the agent restarts, so a
    /// connected keyboard drops for a few seconds, and the tray icon is gone
    /// while it happens — which, unannounced, would look like a crash.
    /// </summary>
    private void ConfirmAndInstall(UpdateManifest manifest)
    {
        var notes = manifest.Notes.Where(n => !string.IsNullOrWhiteSpace(n)).Take(12).ToList();
        var whatsNew = notes.Count == 0
            ? string.Empty
            : "What's new:\r\n" + string.Join("\r\n", notes.Select(n => "• " + n.Trim())) + "\r\n\r\n";
        var restarts = ServiceSetup.IsInstalled()
            ? "The agent and lock screen support restart to install it"
            : "The agent restarts to install it";

        var answer = MessageBox.Show(
            $"Install RemKeys agent build {manifest.Build}?\r\n\r\n" +
            $"You have {AgentVersion.Version}.\r\n\r\n" +
            whatsNew +
            $"{restarts}, so a connected iPhone, iPad or Mac is cut off for a few seconds and then " +
            "reconnects by itself. The tray icon disappears while the update is installed, and RemKeys " +
            "tells you when it is back. If the new build does not start, the current one is put back.\r\n\r\n" +
            "Windows may ask for administrator permission.",
            "RemKeys", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer != DialogResult.Yes) return;

        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
        {
            MessageBox.Show("Could not determine the agent's own path.", "RemKeys",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        try
        {
            // Elevated through the same path as the lock-screen toggle, so the
            // stager never depends on how the tray happened to be started.
            Process.Start(new ProcessStartInfo(exe)
            {
                Arguments = "--stage-update",
                UseShellExecute = true,
                Verb = "runas",
            });
        }
        catch (Win32Exception ex)
        {
            // 1223 = the user declined the UAC prompt.
            _logger.LogInformation("Update was not started: {Message}", ex.Message);
            MessageBox.Show("The update was not installed.", "RemKeys",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        _icon?.ShowBalloonTip(10_000, "RemKeys agent update",
            $"Downloading build {manifest.Build}. RemKeys tells you when it is installed.",
            ToolTipIcon.Info);
    }

    /// <summary>
    /// Read out how the last update went, once, in a dialog — a toast can be
    /// missed, and after a rollback the reason matters. Its own thread, so the
    /// tray keeps working underneath it.
    /// </summary>
    private void OnUpdateResultReady() => Post(ReportLastUpdate);

    private void ReportLastUpdate()
    {
        var result = _updates.TakeResult();
        if (result is null) return;

        var succeeded = result.Succeeded;
        var text = succeeded
            ? $"The RemKeys agent was updated to {result.ToVersion}."
            : $"The RemKeys agent could not be updated to {result.ToVersion}, so {result.FromVersion} was " +
              "put back and is running.\r\n\r\n" + result.Message + "\r\n\r\n" +
              "Details are in the log: " + FileLoggerProvider.CurrentPath(_options.LogDirectory);

        // Said twice on purpose. Windows usually won't let a process that just
        // started in the background take the focus, so the dialog can open
        // behind other windows where a screen reader never meets it; the
        // notification is read out either way.
        _icon?.ShowBalloonTip(10_000, "RemKeys agent update",
            succeeded
                ? $"Updated to {result.ToVersion}."
                : $"Could not update to {result.ToVersion}; {result.FromVersion} was put back.",
            succeeded ? ToolTipIcon.Info : ToolTipIcon.Warning);

        _ = Task.Run(() =>
        {
            if (succeeded) Ui.Info("RemKeys", text);
            else Ui.Error("RemKeys", text);
        });
    }

    private void OnStatusChanged()
    {
        var marshal = _marshal;
        if (marshal is null || !marshal.IsHandleCreated) return;
        try
        {
            marshal.BeginInvoke(UpdateTexts);
        }
        catch (Exception)
        {
            // Shutting down; the final texts no longer matter.
        }
    }

    private void UpdateTexts()
    {
        var text = _status.Description;
        if (_statusItem is not null)
        {
            _statusItem.Text = text;
        }
        if (_icon is not null)
        {
            // NotifyIcon.Text is length-limited (63 chars is safe everywhere).
            var tooltip = "RemKeys agent: " + text;
            _icon.Text = tooltip.Length <= 63 ? tooltip : tooltip[..62] + "…";
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _status.Changed -= OnStatusChanged;
        _updates.Found -= OnUpdateFound;
        _updates.ResultReady -= OnUpdateResultReady;
        var marshal = _marshal;
        if (marshal is not null && marshal.IsHandleCreated)
        {
            try
            {
                marshal.Invoke(() =>
                {
                    if (_icon is not null)
                    {
                        _icon.Visible = false; // otherwise the dead icon lingers until hovered
                        _icon.Dispose();
                    }
                    Application.ExitThread();
                });
            }
            catch (Exception)
            {
                // UI thread already gone; nothing left to clean up.
            }
        }
        _uiThread?.Join(TimeSpan.FromSeconds(2));
        if (_iconHandle != 0)
        {
            DestroyIcon(_iconHandle);
            _iconHandle = 0;
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Distinct 16×16 icon drawn in code (blue circle, white "R") so the exe
    /// ships no asset and never falls back to the generic-app icon.
    /// </summary>
    private static Icon CreateIcon(out nint handle)
    {
        using var bitmap = new Bitmap(16, 16);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var fill = new SolidBrush(Color.FromArgb(0, 120, 215));
            g.FillEllipse(fill, 0, 0, 15, 15);
            using var font = new Font("Segoe UI", 8, FontStyle.Bold, GraphicsUnit.Point);
            var size = g.MeasureString("R", font);
            g.DrawString("R", font, Brushes.White, (16 - size.Width) / 2, (16 - size.Height) / 2);
        }
        handle = bitmap.GetHicon();
        return Icon.FromHandle(handle);
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint hIcon);
}
