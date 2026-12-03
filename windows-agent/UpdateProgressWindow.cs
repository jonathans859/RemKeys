using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RemKeysAgent;

/// <summary>
/// A small window that holds the focus while an update runs, then reports how
/// it went in a message box it owns.
///
/// This exists because of Windows' focus rules. Only a process the user just
/// started can take the focus. The agent that comes back after an update was
/// started in the background by the apply task, so a dialog of its own opens
/// behind other windows, where a screen reader never reaches it. The stager
/// was started by the user's own click, so its window gets the focus. It hands
/// the focus to the new build's progress process before it exits; the
/// progress process runs from the staging folder, so it survives the update
/// and is still the foreground window when the result arrives.
///
/// The text is set once and never changed, because a screen reader doesn't
/// announce a change to text that already has the focus. Each stage (downloading,
/// then installing) is a window of its own, and NVDA reads each one as it
/// appears.
/// </summary>
internal sealed class UpdateProgressWindow : IDisposable
{
    private readonly ManualResetEventSlim _shown = new();
    private readonly Thread _thread;
    private Form? _form;
    private volatile bool _closedByUser;
    private volatile bool _closing;

    public UpdateProgressWindow(string text)
    {
        _thread = new Thread(() => Run(text)) { IsBackground = true };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _shown.Wait(TimeSpan.FromSeconds(10));
    }

    /// <summary>The user closed the window (Escape, Alt+F4 or the button).</summary>
    public bool ClosedByUser => _closedByUser;

    private void Run(string text)
    {
        Application.EnableVisualStyles();

        var form = new Form
        {
            Text = "RemKeys update",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            StartPosition = FormStartPosition.CenterScreen,
            ClientSize = new Size(460, 150),
            TopMost = true,
            ShowInTaskbar = true,
            KeyPreview = true,
        };

        // A read-only edit with the focus: NVDA reads its whole text when the
        // window appears, and the arrow keys can go over it again.
        var box = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            BorderStyle = BorderStyle.None,
            BackColor = SystemColors.Control,
            Text = text,
            Location = new Point(12, 12),
            Size = new Size(436, 90),
            TabIndex = 0,
        };

        var hide = new Button
        {
            Text = "Close this window",
            AutoSize = true,
            Location = new Point(12, 110),
            TabIndex = 1,
        };
        hide.Click += (_, _) => form.Close();

        form.Controls.Add(box);
        form.Controls.Add(hide);
        form.CancelButton = hide;
        form.FormClosing += (_, _) => { if (!_closing) _closedByUser = true; };
        form.Shown += (_, _) =>
        {
            form.Activate();
            box.Focus();
            box.Select(0, 0);
            _shown.Set();
        };

        _form = form;
        Application.Run(form);
        _shown.Set();
    }

    /// <summary>The window's process id may take the focus from this one.</summary>
    public static void AllowFocus(int processId) => AllowSetForegroundWindow(processId);

    /// <summary>
    /// Show <paramref name="text"/> in a message box owned by this window, so
    /// it gets the focus this window has, and close the window once it is
    /// dismissed. Returns when it has been.
    /// </summary>
    public void ShowResult(string text, bool isError)
    {
        var form = _form;
        if (form is null || _closedByUser || !form.IsHandleCreated)
        {
            if (isError) Ui.Error("RemKeys", text); else Ui.Info("RemKeys", text);
            return;
        }

        try
        {
            form.Invoke(() =>
            {
                MessageBox.Show(form, text, "RemKeys", MessageBoxButtons.OK,
                    isError ? MessageBoxIcon.Error : MessageBoxIcon.Information);
                _closing = true;
                form.Close();
            });
        }
        catch (Exception) when (_closedByUser)
        {
            // Closed while the result was on its way: say it the plain way.
            if (isError) Ui.Error("RemKeys", text); else Ui.Info("RemKeys", text);
        }
        _thread.Join(TimeSpan.FromSeconds(5));
    }

    public void Dispose()
    {
        var form = _form;
        if (form is not null && form.IsHandleCreated && !_closedByUser)
        {
            try
            {
                form.Invoke(() => { _closing = true; form.Close(); });
            }
            catch (Exception)
            {
                // Already closing.
            }
        }
        _thread.Join(TimeSpan.FromSeconds(5));
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
