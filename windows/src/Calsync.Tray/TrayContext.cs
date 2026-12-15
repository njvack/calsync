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
    private readonly Dictionary<Account, ToolStripMenuItem> _accountItems = [];
    private readonly HashSet<Account> _signingIn = [];
    private readonly ToolStripMenuItem _startWithWindows;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = (int)Interval.TotalMilliseconds };
    private readonly Control _ui = new();

    private SettingsForm? _settingsForm;
    private ResultsForm? _previewForm;
    private ResultsForm? _copiesForm;

    public TrayContext(SyncController controller)
    {
        _controller = controller;
        _ui.CreateControl(); // For marshalling events onto the UI thread.

        // Sentence case, like Windows 11's own menus.
        _syncNow = new ToolStripMenuItem("Sync now", null, async (_, _) => await _controller.SyncNowAsync());
        _preview = new ToolStripMenuItem("Preview…", null, (_, _) => ShowPreview());
        _copies = new ToolStripMenuItem("Show copies…", null, (_, _) => ShowCopies(removeAll: false));
        _removeAll = new ToolStripMenuItem("Remove all copies…", null, (_, _) => ShowCopies(removeAll: true));
        _startWithWindows = new ToolStripMenuItem("Start with Windows", null, (_, _) => ToggleStartWithWindows());
        foreach (var account in Enum.GetValues<Account>())
            _accountItems[account] = new ToolStripMenuItem("", null, async (_, _) => await SignInOrOut(account));

        var menu = new ContextMenuStrip();
        menu.Items.Add(_status);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.AddRange(_accountItems.Values.ToArray<ToolStripItem>());
        menu.Items.AddRange(new ToolStripItem[]
        {
            new ToolStripSeparator(),
            _syncNow, _preview, _copies, _removeAll,
            new ToolStripSeparator(),
            _startWithWindows,
            new ToolStripMenuItem("Open log", null, (_, _) => OpenLog()),
            new ToolStripMenuItem("Settings…", null, (_, _) => ShowSettings()),
            new ToolStripSeparator(),
            new ToolStripMenuItem("Exit", null, (_, _) => Quit()),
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
        _controller.SignedIn += _ => OnUi(OfferStartWithWindows);
        Refresh();

        // A pass now, every 90 seconds after, and one shortly after waking.
        _timer.Tick += async (_, _) => await _controller.ScheduledPassAsync();
        _timer.Start();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _ = _controller.ScheduledPassAsync();

        if (!_controller.IsSignedIn)
        {
            // IDs first, in Settings. After that, the tray menu is the way in,
            // but Windows hides new tray icons in the overflow, so point to it.
            if (!_controller.CanSignIn(Account.Google) || !_controller.CanSignIn(Account.Microsoft))
                ShowSettings();
            else
                _icon.ShowBalloonTip(10_000, "Calsync", "Click the Calsync icon to sign in to your calendars.", ToolTipIcon.None);
        }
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
        _icon.Icon = _controller.NeedsAttention ? _errorIcon : _okIcon;
        foreach (var (account, item) in _accountItems)
        {
            var name = account.ServiceName();
            item.Text = _signingIn.Contains(account) ? $"Signing in to {name}…"
                : _controller.AccountLabel(account) is null ? $"Sign in to {name}…"
                : $"Sign out of {name}";
            item.Enabled = !_signingIn.Contains(account);
        }
        _startWithWindows.Checked = LaunchAtLogin.IsEnabled;
        var signedIn = _controller.IsSignedIn;
        _syncNow.Enabled = signedIn && !_controller.IsSyncing;
        _preview.Enabled = _copies.Enabled = _removeAll.Enabled = signedIn;
    }

    private async Task SignInOrOut(Account account)
    {
        if (_controller.AccountLabel(account) is not null)
        {
            _controller.SignOut(account);
            return;
        }
        if (!_controller.CanSignIn(account))
        {
            ShowSettings();
            return;
        }
        _signingIn.Add(account);
        Refresh();
        try
        {
            using var browser = new LoopbackAuthenticator(uri => Program.OpenInShell(uri.AbsoluteUri));
            await _controller.SignInAsync(account, browser);
        }
        catch (Exception e)
        {
            var message = e is SyncException ? e.Message : $"{e.GetType().Name}: {e.Message}";
            _controller.Log.Write($"{account}: sign-in failed: {message}");
            _icon.ShowBalloonTip(10_000, $"Couldn't sign in to {account.ServiceName()}", message, ToolTipIcon.Warning);
        }
        finally
        {
            _signingIn.Remove(account);
            Refresh();
        }
    }

    private void ToggleStartWithWindows()
    {
        try { LaunchAtLogin.Set(!LaunchAtLogin.IsEnabled); }
        catch (Exception e) { MessageBox.Show(e.Message, "Start with Windows", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        Refresh();
        if (_settingsForm is { IsDisposed: false }) _settingsForm.RefreshStartWithWindows();
    }

    /// <summary>Asked once, the first time both accounts are signed in.</summary>
    private void OfferStartWithWindows()
    {
        var s = _controller.Settings;
        if (!_controller.IsSignedIn || s.OfferedStartWithWindows || LaunchAtLogin.IsEnabled) return;
        s.OfferedStartWithWindows = true;
        _controller.SaveSettings();
        var answer = MessageBox.Show(
            "Calsync only syncs while it's running. Start it automatically when you sign in to Windows?\n\nYou can change this later from the Calsync menu.",
            "Start Calsync with Windows?", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (answer == DialogResult.Yes) ToggleStartWithWindows();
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
