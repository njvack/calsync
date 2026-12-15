using Calsync.Core;
using Microsoft.Win32;

namespace Calsync.Tray;

/// <summary>The tray icon, its menu, and the sync schedule.</summary>
internal sealed class TrayContext : ApplicationContext
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(90);

    private readonly SyncController _controller;
    private readonly NotifyIcon _icon;
    private readonly Icon _okIcon = LoadIcon("calsync.ico");
    private readonly Icon _errorIcon = LoadIcon("calsync-error.ico");
    private readonly ToolStripMenuItem _status = new() { Enabled = false };
    private readonly ToolStripMenuItem _syncNow;
    private readonly ToolStripMenuItem _preview;
    private readonly ToolStripMenuItem _copies;
    private readonly ToolStripMenuItem _removeAll;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = (int)Interval.TotalMilliseconds };
    private readonly Control _ui = new();

    private SettingsForm? _settingsForm;
    private ResultsForm? _previewForm;
    private ResultsForm? _copiesForm;

    public TrayContext(SyncController controller)
    {
        _controller = controller;
        _ui.CreateControl(); // For marshalling events onto the UI thread.

        _syncNow = new ToolStripMenuItem("Sync Now", null, async (_, _) => await _controller.SyncNowAsync());
        _preview = new ToolStripMenuItem("Preview…", null, (_, _) => ShowPreview());
        _copies = new ToolStripMenuItem("Show Copies…", null, (_, _) => ShowCopies(removeAll: false));
        _removeAll = new ToolStripMenuItem("Remove All Copies…", null, (_, _) => ShowCopies(removeAll: true));

        var menu = new ContextMenuStrip();
        menu.Items.AddRange(new ToolStripItem[]
        {
            _status,
            new ToolStripSeparator(),
            _syncNow, _preview, _copies, _removeAll,
            new ToolStripSeparator(),
            new ToolStripMenuItem("Open Log", null, (_, _) => OpenLog()),
            new ToolStripMenuItem("Settings…", null, (_, _) => ShowSettings()),
            new ToolStripSeparator(),
            new ToolStripMenuItem("Quit Calsync", null, (_, _) => Quit()),
        });
        menu.Opening += (_, _) => Refresh();

        _icon = new NotifyIcon { Icon = _okIcon, ContextMenuStrip = menu, Visible = true, Text = "Calsync" };
        _icon.MouseClick += (_, e) =>
        {
            // Left click opens the menu too, like the Mac menu bar icon.
            if (e.Button == MouseButtons.Left)
                typeof(NotifyIcon).GetMethod("ShowContextMenu",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.Invoke(_icon, null);
        };

        _controller.Changed += () => OnUi(Refresh);
        Refresh();

        // A pass now, every 90 seconds after, and one shortly after waking.
        _timer.Tick += async (_, _) => await _controller.ScheduledPassAsync();
        _timer.Start();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _ = _controller.ScheduledPassAsync();

        if (!_controller.IsSignedIn) ShowSettings();
    }

    private static Icon LoadIcon(string name)
    {
        using var stream = typeof(TrayContext).Assembly.GetManifestResourceStream($"Calsync.Tray.{name}")
            ?? throw new InvalidOperationException($"Missing resource {name}");
        return new Icon(stream);
    }

    private void OnUi(Action action)
    {
        if (_ui.InvokeRequired) _ui.BeginInvoke(action);
        else action();
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        switch (e.Mode)
        {
            case PowerModes.Resume:
                OnUi(async () =>
                {
                    // Give the network a moment to come back.
                    await Task.Delay(TimeSpan.FromSeconds(5));
                    await _controller.ScheduledPassAsync();
                });
                break;
            case PowerModes.Suspend:
                // Hand the lease to another computer instead of making it wait.
                // Windows gives us only a moment here, so don't wait long.
                // Task.Run keeps the wait from deadlocking on the UI thread's context.
                Task.Run(_controller.ReleaseLeaseAsync).Wait(TimeSpan.FromSeconds(3));
                break;
        }
    }

    private void Refresh()
    {
        var status = _controller.StatusLine;
        _status.Text = status;
        // Tooltip text is limited to 127 characters.
        var tip = $"Calsync: {status}";
        _icon.Text = tip.Length > 127 ? tip[..124] + "…" : tip;
        _icon.Icon = _controller.HasError ? _errorIcon : _okIcon;
        var signedIn = _controller.IsSignedIn;
        _syncNow.Enabled = signedIn && !_controller.IsSyncing;
        _preview.Enabled = _copies.Enabled = _removeAll.Enabled = signedIn;
    }

    private void ShowSettings()
    {
        if (_settingsForm is { IsDisposed: false })
        {
            _settingsForm.Activate();
            return;
        }
        _settingsForm = new SettingsForm(_controller);
        _settingsForm.Show();
        _settingsForm.Activate();
    }

    private void ShowPreview()
    {
        if (_previewForm is { IsDisposed: false })
        {
            _previewForm.Activate();
            _previewForm.Reload();
            return;
        }
        _previewForm = ResultsForm.Preview(_controller);
        _previewForm.Show();
        _previewForm.Activate();
        _previewForm.Reload();
    }

    private void ShowCopies(bool removeAll)
    {
        if (_copiesForm is not { IsDisposed: false })
        {
            _copiesForm = ResultsForm.Copies(_controller);
            _copiesForm.Show();
        }
        _copiesForm.Activate();
        _copiesForm.Reload(confirmRemoveAll: removeAll);
    }

    private void OpenLog()
    {
        if (!File.Exists(_controller.Log.Path)) _controller.Log.Write("log started");
        Program.OpenInShell(_controller.Log.Path);
    }

    private void Quit()
    {
        _timer.Stop();
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _icon.Visible = false;
        _icon.Dispose();
        ExitThread();
    }
}
