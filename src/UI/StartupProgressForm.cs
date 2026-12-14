using System.Text;

namespace DSHLauncher;

internal sealed class StartupProgressForm : Form
{
    private const int CollapsedClientHeight = 190;
    private const int ExpandedClientHeight = 460;
    private const int MaxLogChars = 80_000;

    private readonly Func<Action<string>, Task<RunningSession>> _start;
    private readonly Action _cancel;
    private readonly Label _status;
    private readonly ModernProgressBar _progress;
    private readonly Button _toggleLogsButton;
    private readonly Button _cancelButton;
    private readonly RoundedCard _logCard;
    private readonly TextBox _liveLogBox;
    private readonly System.Windows.Forms.Timer _logTimer = new() { Interval = 300 };
    private readonly Dictionary<string, (string Label, LogTailer Tailer)> _tracked = new(StringComparer.OrdinalIgnoreCase);
    private readonly DateTime _startedAtUtc = DateTime.UtcNow.AddSeconds(-2);
    private readonly string _logDir;
    private bool _expanded;

    public RunningSession? Session { get; private set; }
    public Exception? Failure { get; private set; }

    public StartupProgressForm(Func<Action<string>, Task<RunningSession>> start, Action cancel)
    {
        _start = start; _cancel = cancel;
        _logDir = Path.GetDirectoryName(LogService.SupervisorLogPath) ?? "";

        UiTheme.ConfigureForm(this, "DSH Multi-Engine — Starting", new Size(660, CollapsedClientHeight));
        ControlBox = false; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;

        var title = UiTheme.Label("Starting DSH services", title: true); title.Location = new Point(28, 20); title.Size = new Size(588, 32); Controls.Add(title);
        _status = UiTheme.Label("Starting...", muted: true); _status.Location = new Point(28, 56); _status.Size = new Size(588, 36); Controls.Add(_status);
        _progress = new ModernProgressBar { Location = new Point(28, 104), Size = new Size(588, 8) }; Controls.Add(_progress);

        _toggleLogsButton = UiTheme.Button("Show more"); _toggleLogsButton.Location = new Point(28, 134); _toggleLogsButton.Size = new Size(118, 36);
        _toggleLogsButton.Click += (_, _) => ToggleLogsDrawer(); Controls.Add(_toggleLogsButton);

        _cancelButton = UiTheme.Button("Cancel"); _cancelButton.Location = new Point(512, 134); _cancelButton.Size = new Size(104, 36);
        _cancelButton.Click += (_, _) => { _cancelButton.Enabled = false; _status.Text = "Cancelling startup and rolling back what this attempt started..."; _cancel(); };
        Controls.Add(_cancelButton);

        _logCard = new RoundedCard { Location = new Point(28, 186), Size = new Size(588, 252), FillColor = Color.FromArgb(12, 14, 20), BorderColor = Palette.Border, Padding = new Padding(8), Visible = false };
        _liveLogBox = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, BackColor = Color.FromArgb(12, 14, 20), ForeColor = Palette.Text, BorderStyle = BorderStyle.None };
        DarkChrome.ApplyDarkScrollbars(_liveLogBox);
        _logCard.Controls.Add(_liveLogBox); Controls.Add(_logCard);

        InitializeLogTracking();
        _logTimer.Tick += (_, _) => PollStartupLogs();
        _logTimer.Start();

        Shown += async (_, _) =>
        {
            try { Session = await _start(s => { if (!IsDisposed && IsHandleCreated) BeginInvoke(new Action(() => _status.Text = s)); }); DialogResult = DialogResult.OK; }
            catch (Exception ex) { Failure = ex; DialogResult = DialogResult.Abort; }
            Close();
        };

        UiTheme.Apply(this);
        _liveLogBox.Font = new Font("Consolas", 8.5F);
        _liveLogBox.BackColor = Color.FromArgb(12, 14, 20);
        _liveLogBox.ForeColor = Palette.Text;
        _liveLogBox.BorderStyle = BorderStyle.None;
    }

    private void ToggleLogsDrawer()
    {
        _expanded = !_expanded;
        _toggleLogsButton.Text = _expanded ? "Show less" : "Show more";
        _logCard.Visible = _expanded;
        ClientSize = new Size(ClientSize.Width, (int)((_expanded ? ExpandedClientHeight : CollapsedClientHeight) * DeviceDpi / 96.0));
        if (_expanded) { PollStartupLogs(); _liveLogBox.SelectionStart = _liveLogBox.TextLength; _liveLogBox.ScrollToCaret(); }
    }

    private void InitializeLogTracking()
    {
        var supLog = LogService.SupervisorLogPath;
        if (!string.IsNullOrWhiteSpace(supLog)) _tracked[supLog] = ("launcher", new LogTailer(supLog, initialBytes: 2048));
    }

    private void PollStartupLogs()
    {
        if (IsDisposed) return;
        // New engine/DSH log files appear while startup progresses; each is tailed from its beginning, only once and incrementally.
        if (!string.IsNullOrWhiteSpace(_logDir) && Directory.Exists(_logDir))
        {
            try
            {
                foreach (var pattern in new[] { "strata-server-*.log", "llama-server-*.log", "dsh-server-*.log", "searxng-compose*.log" })
                    foreach (var file in Directory.GetFiles(_logDir, pattern))
                    {
                        if (_tracked.ContainsKey(file)) continue;
                        if (new FileInfo(file).LastWriteTimeUtc < _startedAtUtc) continue;
                        var name = Path.GetFileName(file);
                        var label = name.StartsWith("dsh-", StringComparison.OrdinalIgnoreCase) ? "dsh"
                            : name.StartsWith("strata-", StringComparison.OrdinalIgnoreCase) ? "strata"
                            : name.StartsWith("searxng", StringComparison.OrdinalIgnoreCase) ? "searxng" : "llama";
                        _tracked[file] = (label, new LogTailer(file, initialBytes: 64 * 1024));
                    }
            }
            catch { }
        }

        var appended = new StringBuilder();
        foreach (var (label, tailer) in _tracked.Values)
            foreach (var line in tailer.ReadNewLines())
                if (line.Length > 0) appended.Append('[').Append(label).Append("] ").AppendLine(line);
        if (appended.Length == 0) return;
        if (_liveLogBox.TextLength + appended.Length > MaxLogChars)
        {
            var combined = _liveLogBox.Text + appended;
            var keep = combined[Math.Max(0, combined.Length - MaxLogChars)..];
            var cut = keep.IndexOf('\n');
            _liveLogBox.Text = cut > 0 ? keep[(cut + 1)..] : keep;
        }
        else _liveLogBox.AppendText(appended.ToString());
        if (_expanded) { _liveLogBox.SelectionStart = _liveLogBox.TextLength; _liveLogBox.ScrollToCaret(); }
    }

    protected override void OnFormClosed(FormClosedEventArgs e) { _logTimer.Stop(); _logTimer.Dispose(); base.OnFormClosed(e); }
}
