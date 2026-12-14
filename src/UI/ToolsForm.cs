namespace DSHLauncher;

/// <summary>Maintenance tools: backups and restore, diagnostics export, folders, and the history of previous sessions.</summary>
internal sealed class ToolsForm : Form
{
    private readonly LauncherOptions _options;
    private readonly ISessionController? _session;
    private readonly RunningSession? _running;
    private readonly ListBox _backups = new();
    private readonly TextBox _history = new();
    private readonly Label _status;

    public ToolsForm(LauncherOptions options, ISessionController? session = null, RunningSession? running = null)
    {
        _options = options; _session = session; _running = running;
        UiTheme.ConfigureForm(this, "DSH Multi-Engine — Tools", new Size(820, 560), new Size(700, 480));

        var title = UiTheme.Label("Tools", title: true); title.Location = new Point(24, 16); title.Size = new Size(400, 32); Controls.Add(title);
        var sub = UiTheme.Label($"Data folder: {options.Paths.Root}", muted: true);
        sub.Location = new Point(24, 50); sub.Size = new Size(760, 22); sub.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right; Controls.Add(sub);

        var layout = new TableLayoutPanel { Location = new Point(24, 84), Size = new Size(772, 380), ColumnCount = 2, RowCount = 1, Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50)); layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var left = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0, 0, 8, 0) };
        var backupLabel = UiTheme.Label("Backups (settings, arguments, DSH environment, state, launch profiles)", muted: true); backupLabel.Dock = DockStyle.Top; backupLabel.Height = 40;
        _backups.Dock = DockStyle.Fill; _backups.BackColor = Color.FromArgb(12, 14, 20); _backups.ForeColor = Palette.Text; _backups.BorderStyle = BorderStyle.None; _backups.Font = new Font("Consolas", 9F);
        var backupButtons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 44, FlowDirection = FlowDirection.LeftToRight, WrapContents = true };
        var create = UiTheme.Button("Back up now"); create.Size = new Size(116, 34);
        var withSecrets = new ModernCheckBox { Text = "Include secrets", Size = new Size(140, 30) };
        var restore = UiTheme.Button("Restore selected"); restore.Size = new Size(130, 34);
        backupButtons.Controls.AddRange([create, withSecrets, restore]);
        left.Controls.Add(_backups); left.Controls.Add(backupLabel); left.Controls.Add(backupButtons);

        var right = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 0, 0, 0) };
        var historyLabel = UiTheme.Label("Previous sessions (newest first)", muted: true); historyLabel.Dock = DockStyle.Top; historyLabel.Height = 40;
        _history.Dock = DockStyle.Fill; _history.Multiline = true; _history.ReadOnly = true; _history.ScrollBars = ScrollBars.Both; _history.WordWrap = false;
        _history.BackColor = Color.FromArgb(12, 14, 20); _history.ForeColor = Palette.Text; _history.BorderStyle = BorderStyle.None; _history.Font = new Font("Consolas", 8.5F);
        right.Controls.Add(_history); right.Controls.Add(historyLabel);
        layout.Controls.Add(left, 0, 0); layout.Controls.Add(right, 1, 0);
        Controls.Add(layout);

        _status = UiTheme.Label("", muted: true); _status.Location = new Point(24, 470); _status.Size = new Size(772, 22); _status.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right; Controls.Add(_status);

        var bar = new FlowLayoutPanel { Location = new Point(24, 496), Size = new Size(772, 46), FlowDirection = FlowDirection.LeftToRight, Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };
        var diag = UiTheme.Button("Export diagnostics"); diag.Size = new Size(150, 36);
        var data = UiTheme.Button("Open data folder"); data.Size = new Size(140, 36);
        var logs = UiTheme.Button("Open logs folder"); logs.Size = new Size(140, 36);
        var close = UiTheme.Button("Close", primary: true); close.Size = new Size(90, 36); close.DialogResult = DialogResult.Cancel;
        bar.Controls.AddRange([diag, data, logs, close]); Controls.Add(bar); CancelButton = close;

        create.Click += (_, _) => Run(() => { var p = BackupService.Create(_options.Paths, "manual", withSecrets.Checked, _options.BackupRetentionCount); Say($"Backup created: {Path.GetFileName(p)}"); RefreshBackups(); });
        restore.Click += (_, _) => RestoreSelected();
        diag.Click += (_, _) => Run(() =>
        {
            var path = DiagnosticsExporter.Export(_options, _session, _running);
            Say($"Diagnostics written: {path}");
            ShellHelper.OpenFolder(_options.Paths.BackupDirectory);
        });
        data.Click += (_, _) => Report(ShellHelper.OpenFolder(_options.Paths.Root, createIfMissing: true));
        logs.Click += (_, _) => Report(ShellHelper.OpenFolder(_options.Paths.LogsDirectory, createIfMissing: true));

        UiTheme.Apply(this);
        _backups.BackColor = Color.FromArgb(12, 14, 20); _history.BackColor = Color.FromArgb(12, 14, 20);
        RefreshBackups(); RefreshHistory();
    }

    private void Say(string text) => _status.Text = text;
    private void Report(ShellResult result) { if (!result.Success) MessageBox.Show(this, result.Message, "Could not open folder", MessageBoxButtons.OK, MessageBoxIcon.Warning); }

    private void Run(Action action)
    {
        try { action(); }
        catch (Exception ex) { LogService.For("tools").Error("Tool action failed", ex); MessageBox.Show(this, ex.Message, "DSH Launcher", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    private void RefreshBackups()
    {
        _backups.Items.Clear();
        foreach (var b in BackupService.List(_options.Paths)) _backups.Items.Add(new BackupItem(b));
        if (_backups.Items.Count == 0) _backups.Items.Add("(no backups yet)");
    }

    private void RefreshHistory()
    {
        var lines = SessionHistory.Read(_options.Paths.SessionHistoryFile, 40).Select(r => r.Kind == "ended"
            ? $"{r.Time:yyyy-MM-dd HH:mm}  ENDED   {r.Engine,-8} {r.Model}  after {TimeSpan.FromSeconds(r.DurationSeconds):hh\\:mm\\:ss}{(r.Restarts > 0 ? $", {r.Restarts} auto-restart(s)" : "")}"
            : r.Success ? $"{r.Time:yyyy-MM-dd HH:mm}  LAUNCH  {r.Engine,-8} {r.Model}  ready in {r.DurationSeconds:0.0}s"
                        : $"{r.Time:yyyy-MM-dd HH:mm}  FAILED  {r.Engine,-8} {r.Model}  at {r.FailedStage}: {r.Error}");
        _history.Text = lines.Any() ? string.Join(Environment.NewLine, lines) : "(no sessions recorded yet)";
    }

    private void RestoreSelected()
    {
        if (_backups.SelectedItem is not BackupItem item) { Say("Select a backup first."); return; }
        var confirm = MessageBox.Show(this,
            $"Restore settings from:\r\n{item.Info.Display}\r\n\r\nCurrent settings are backed up first. A running session keeps using what it already loaded; restored settings apply to the next launch.",
            "Restore backup", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes) return;
        Run(() =>
        {
            var result = BackupService.Restore(_options.Paths, item.Info.Path);
            Say($"Restored {result.RestoredFiles.Count} file(s). Safety backup: {Path.GetFileName(result.SafetyBackup)}");
            RefreshBackups();
        });
    }

    private sealed class BackupItem(BackupInfo info)
    {
        public BackupInfo Info { get; } = info;
        public override string ToString() => Info.Display;
    }
}
