using Calsync.Core;

namespace Calsync.Tray;

/// <summary>The counterpart of the Mac app's Settings window. Changes save as you make them.</summary>
internal sealed class SettingsForm : Form
{
    private readonly SyncController _controller;
    private readonly AppSettings _s;
    private readonly TableLayoutPanel _table;
    private readonly Label _problem = new() { ForeColor = Color.Firebrick, AutoSize = true };
    private readonly Dictionary<Account, (Label Status, Button Button, Label Error)> _accounts = [];
    private readonly ToolTip _tips = new();
    private readonly TextBox _googleId;
    private readonly TextBox _googleSecret;
    private readonly CheckBox _startWithWindows = new() { Text = "Start with Windows", AutoSize = true };
    private bool _loading = true;

    public SettingsForm(SyncController controller)
    {
        _controller = controller;
        _s = controller.Settings;

        Text = "Calsync Settings";
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);

        _table = new TableLayoutPanel
        {
            ColumnCount = 2,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill,
        };
        _table.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 380));
        Controls.Add(_table);

        Header("Google");
        _googleId = TextRow("Client ID", _s.GoogleClientId, v => _s.GoogleClientId = v, "1234-abcd.apps.googleusercontent.com");
        _googleSecret = TextRow("Client secret", _s.GoogleClientSecret, v => _s.GoogleClientSecret = v);
        var import = new Button { Text = "Import client JSON…", AutoSize = true };
        import.Click += (_, _) => ImportGoogleJson();
        Row("", import);
        TextRow("Calendar ID", _s.GoogleCalendarId, v => _s.GoogleCalendarId = v);
        AccountRow(Account.Google);
        Note("Use an OAuth client of type Desktop app (the one calsync.py uses).");

        Header("Microsoft");
        TextRow("Client ID", _s.MicrosoftClientId, v => _s.MicrosoftClientId = v);
        TextRow("Tenant ID", _s.MicrosoftTenantId, v => _s.MicrosoftTenantId = v);
        AccountRow(Account.Microsoft);
        Note("The app registration needs the redirect URI http://localhost under Mobile and desktop applications.");

        Header("Sync");
        CheckRow("Sync automatically every 90 seconds", _s.SyncAutomatically, v => _s.SyncAutomatically = v);
        NumberRow("Days back", _s.DaysBack, 0, 365, v => _s.DaysBack = v);
        NumberRow("Days ahead", _s.DaysAhead, 1, 730, v => _s.DaysAhead = v);
        NumberRow("Settle time (seconds)", _s.SettleSeconds, 0, 3600, v => _s.SettleSeconds = v);
        NumberRow("Shortest title for prefix match", _s.MinPrefix, 1, 100, v => _s.MinPrefix = v);
        TextRow("Title for private events", _s.PrivateTitle, v => _s.PrivateTitle = v);
        CheckRow("Log network failures", _s.LogNetworkFailures, v => _s.LogNetworkFailures = v);
        Row("", _problem);

        Header("General");
        _startWithWindows.Checked = LaunchAtLogin.IsEnabled;
        _startWithWindows.CheckedChanged += (_, _) =>
        {
            if (_startWithWindows.Checked == LaunchAtLogin.IsEnabled) return;
            try { LaunchAtLogin.Set(_startWithWindows.Checked); }
            catch (Exception e) { MessageBox.Show(this, e.Message, "Start with Windows", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        Row("", _startWithWindows);

        _controller.Changed += OnControllerChanged;
        FormClosed += (_, _) => _controller.Changed -= OnControllerChanged;
        _loading = false;
        RefreshState();
    }

    /// <summary>The tray menu changed it.</summary>
    public void RefreshStartWithWindows() => _startWithWindows.Checked = LaunchAtLogin.IsEnabled;

    private void OnControllerChanged()
    {
        if (IsDisposed) return;
        if (InvokeRequired) BeginInvoke(RefreshState);
        else RefreshState();
    }

    private void Changed()
    {
        if (_loading) return;
        _controller.SaveSettings();
        RefreshState();
    }

    private void RefreshState()
    {
        _problem.Text = _s.SyncSettingsProblem ?? "";
        foreach (var (account, row) in _accounts)
        {
            var label = _controller.AccountLabel(account);
            if (row.Button.Tag is "busy") continue;
            row.Status.Text = label is null ? "Not signed in" : $"Signed in as {label}";
            row.Status.ForeColor = label is null ? SystemColors.GrayText : SystemColors.ControlText;
            row.Button.Text = label is null ? "Sign In" : "Sign Out";
            string? configProblem = null;
            try { _ = account == Account.Google ? _s.GoogleConfig() : _s.MicrosoftConfig(); }
            catch (SyncException e) { configProblem = e.Message; }
            row.Button.Enabled = label is not null || configProblem is null;
            if (label is null && configProblem is not null && row.Error.Tag is not "signin")
                row.Error.Text = configProblem;
            else if (row.Error.Tag is not "signin")
                row.Error.Text = "";
        }
    }

    // MARK: Rows

    private void Row(string label, Control control)
    {
        _table.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 6, 12, 3) });
        control.Margin = new Padding(3);
        _table.Controls.Add(control);
    }

    private void Header(string text)
    {
        var header = new Label
        {
            Text = text,
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Margin = new Padding(3, _table.Controls.Count == 0 ? 3 : 14, 3, 3),
        };
        _table.Controls.Add(header);
        _table.SetColumnSpan(header, 2);
    }

    private void Note(string text) =>
        Row("", new Label { Text = text, AutoSize = true, MaximumSize = new Size(380, 0), ForeColor = SystemColors.GrayText });

    private TextBox TextRow(string label, string value, Action<string> set, string? placeholder = null)
    {
        var box = new TextBox { Text = value, Width = 370, PlaceholderText = placeholder ?? "" };
        box.TextChanged += (_, _) => { set(box.Text); Changed(); };
        Row(label, box);
        return box;
    }

    private void NumberRow(string label, int value, int min, int max, Action<int> set)
    {
        var box = new NumericUpDown { Minimum = min, Maximum = max, Value = Math.Clamp(value, min, max), Width = 90 };
        box.ValueChanged += (_, _) => { set((int)box.Value); Changed(); };
        Row(label, box);
    }

    private void CheckRow(string text, bool value, Action<bool> set)
    {
        var box = new CheckBox { Text = text, Checked = value, AutoSize = true };
        box.CheckedChanged += (_, _) => { set(box.Checked); Changed(); };
        Row("", box);
    }

    private void AccountRow(Account account)
    {
        var status = new Label { AutoSize = true, Anchor = AnchorStyles.Left };
        var button = new Button { AutoSize = true };
        var error = new Label { AutoSize = true, MaximumSize = new Size(380, 0), ForeColor = Color.Firebrick };
        var line = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        line.Controls.Add(button);
        line.Controls.Add(status);
        Row("Account", line);
        Row("", error);
        _accounts[account] = (status, button, error);
        button.Click += async (_, _) => await SignInOrOut(account);
    }

    private async Task SignInOrOut(Account account)
    {
        var (status, button, error) = _accounts[account];
        if (_controller.AccountLabel(account) is not null)
        {
            _controller.SignOut(account);
            return;
        }
        button.Tag = "busy";
        button.Enabled = false;
        status.Text = "Finish signing in in your browser…";
        error.Text = "";
        error.Tag = null;
        try
        {
            using var browser = new LoopbackAuthenticator(uri => Program.OpenInShell(uri.AbsoluteUri));
            await _controller.SignInAsync(account, browser);
        }
        catch (Exception e)
        {
            error.Text = e is SyncException ? e.Message : $"{e.GetType().Name}: {e.Message}";
            error.Tag = "signin";
        }
        finally
        {
            button.Tag = null;
            RefreshState();
            Activate();
        }
    }

    private void ImportGoogleJson()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Choose the client_secret JSON from Google Cloud Console",
            Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*",
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "\\Downloads",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            _s.ImportGoogleClientJson(File.ReadAllText(dialog.FileName));
        }
        catch (Exception e) when (e is SyncException or IOException)
        {
            MessageBox.Show(this, e.Message, "Import client JSON", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        // Setting the boxes saves through their change handlers.
        var (id, secret) = (_s.GoogleClientId, _s.GoogleClientSecret);
        _googleId.Text = id;
        _googleSecret.Text = secret;
        Changed();
    }
}
