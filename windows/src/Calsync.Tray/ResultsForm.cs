using Calsync.Core;

namespace Calsync.Tray;

/// <summary>
/// A list of log-style lines with a summary and Refresh. Used for Preview
/// (calsync.py's <c>run --dry-run</c>) and Show Copies (<c>ours [--delete]</c>).
/// </summary>
internal sealed class ResultsForm : Form
{
    private readonly Label _summary = new() { AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = SystemColors.GrayText };
    private readonly ListBox _list = new()
    {
        Dock = DockStyle.Fill,
        Font = new Font(FontFamily.GenericMonospace, 9f),
        HorizontalScrollbar = true,
        IntegralHeight = false,
        SelectionMode = SelectionMode.MultiExtended,
    };
    private readonly Button _refresh = new() { Text = "Refresh", AutoSize = true };
    private readonly Button? _removeAll;
    private readonly Func<ResultsForm, Task> _load;
    private bool _working;

    /// <summary>What the copies window found on its last load.</summary>
    private List<OurCopy> _copies = [];

    private ResultsForm(string title, Func<ResultsForm, Task> load, bool withRemoveAll)
    {
        _load = load;
        Text = title;
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        Size = new Size(760, 460);
        MinimumSize = new Size(480, 300);
        Padding = new Padding(10);

        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false };
        bar.Controls.Add(_refresh);
        if (withRemoveAll)
        {
            _removeAll = new Button { Text = "Remove All…", AutoSize = true, Enabled = false };
            bar.Controls.Add(_removeAll);
        }
        bar.Controls.Add(_summary);
        Controls.Add(_list);
        Controls.Add(bar);

        _refresh.Click += (_, _) => Reload();

        // Ctrl+C copies the selected lines.
        _list.KeyDown += (_, e) =>
        {
            if (e.Control && e.KeyCode == Keys.C && _list.SelectedItems.Count > 0)
                Clipboard.SetText(string.Join(Environment.NewLine, _list.SelectedItems.Cast<object>()));
        };
    }

    public static ResultsForm Preview(SyncController controller) => new("Calsync Preview", async form =>
    {
        form.Show("Checking both calendars…", []);
        try
        {
            var r = await controller.PreviewAsync();
            var summary = $"Dry run: {r.GoogleCount} Google, {r.OutlookCount} Outlook events in window";
            form.Show(r.Actions.Count == 0 ? $"{summary}. Nothing to do." : summary, r.Actions.Select(a => a.Line));
        }
        catch (Exception e)
        {
            form.ShowError(e);
        }
    }, withRemoveAll: false);

    public static ResultsForm Copies(SyncController controller)
    {
        var form = new ResultsForm("Calsync Copies", async f =>
        {
            f.Show("Loading…", []);
            try
            {
                f._copies = await controller.ListCopiesAsync();
                f.Show($"{f._copies.Count} copies made by calsync in the sync window", f._copies.Select(c => c.Line));
            }
            catch (Exception e)
            {
                f._copies = [];
                f.ShowError(e);
            }
        }, withRemoveAll: true);
        form._removeAll!.Click += async (_, _) => await form.RemoveAll(controller);
        return form;
    }

    /// <summary>Loads again. With <paramref name="confirmRemoveAll"/>, asks to remove the copies once counted.</summary>
    public async void Reload(bool confirmRemoveAll = false)
    {
        if (_working) return;
        _working = true;
        _refresh.Enabled = false;
        if (_removeAll is not null) _removeAll.Enabled = false;
        try
        {
            await _load(this);
        }
        finally
        {
            _working = false;
            if (!IsDisposed)
            {
                _refresh.Enabled = true;
                if (_removeAll is not null) _removeAll.Enabled = _copies.Count > 0;
            }
        }
        if (confirmRemoveAll && _removeAll is not null && _copies.Count > 0 && !IsDisposed)
            _removeAll.PerformClick();
    }

    private async Task RemoveAll(SyncController controller)
    {
        if (_copies.Count == 0) return;
        var answer = MessageBox.Show(this,
            "This deletes every event calsync created. Your own events aren't touched. "
            + "Turn off automatic sync first, or the next pass will recreate them.",
            $"Remove {_copies.Count} copies from both calendars?",
            MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.OK) return;
        _working = true;
        _refresh.Enabled = _removeAll!.Enabled = false;
        try
        {
            await controller.DeleteCopiesAsync(_copies);
        }
        catch (Exception e)
        {
            ShowError(e);
            MessageBox.Show(this, Message(e), "Remove copies", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        _working = false;
        Reload();
    }

    private void Show(string summary, IEnumerable<string> lines)
    {
        if (IsDisposed) return;
        _summary.ForeColor = SystemColors.GrayText;
        _summary.Text = summary;
        _list.BeginUpdate();
        _list.Items.Clear();
        _list.Items.AddRange(lines.Cast<object>().ToArray());
        _list.EndUpdate();
    }

    private void ShowError(Exception e)
    {
        if (IsDisposed) return;
        Show("", []);
        _summary.ForeColor = Color.Firebrick;
        _summary.Text = Message(e);
    }

    private static string Message(Exception e) => e is SyncException ? e.Message : $"{e.GetType().Name}: {e.Message}";
}
