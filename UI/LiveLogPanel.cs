using System.Text;

namespace DSHLauncher;

/// <summary>
/// Live view of one or more log files. Uses <see cref="MultiLogTailer"/>: only newly appended data is read (not the whole file every
/// tick), rotation/truncation/replacement are handled, and everything shown is redacted. Polling pauses while the panel is hidden.
/// </summary>
internal sealed class LiveLogPanel : Panel
{
    private const int MaxChars = 120_000;
    private readonly MultiLogTailer? _tailer;
    private readonly TextBox _box;
    private readonly ModernCheckBox _autoScroll;
    private readonly System.Windows.Forms.Timer _pollTimer = new() { Interval = 500 };

    public LiveLogPanel(IEnumerable<(string Label, string Path)> sources, string? emptyMessage = null)
    {
        Dock = DockStyle.Fill; BackColor = Color.FromArgb(12, 14, 20);
        var toolbar = new Panel { Dock = DockStyle.Top, Height = 38, BackColor = Palette.Surface };
        _autoScroll = new ModernCheckBox { Text = "Auto-scroll", Checked = true, Width = 104, Height = 26, Location = new Point(10, 6) };
        var clearBtn = UiTheme.Button("Clear"); clearBtn.Size = new Size(76, 26); clearBtn.Location = new Point(120, 6);
        var copyBtn = UiTheme.Button("Copy"); copyBtn.Size = new Size(76, 26); copyBtn.Location = new Point(204, 6);
        toolbar.Controls.AddRange([_autoScroll, clearBtn, copyBtn]);

        _box = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, BackColor = Color.FromArgb(12, 14, 20), ForeColor = Palette.Text, BorderStyle = BorderStyle.None, Font = new Font("Consolas", 9F) };
        DarkChrome.ApplyDarkScrollbars(_box);
        clearBtn.Click += (_, _) => _box.Clear();
        copyBtn.Click += (_, _) => { if (!string.IsNullOrEmpty(_box.Text)) Clipboard.SetText(_box.Text); };
        Controls.Add(_box); Controls.Add(toolbar);

        var tailer = new MultiLogTailer(sources.Where(s => !string.IsNullOrWhiteSpace(s.Path)));
        if (tailer.SourceCount == 0 && !string.IsNullOrWhiteSpace(emptyMessage)) _box.Text = emptyMessage;
        else if (tailer.SourceCount > 0)
        {
            _tailer = tailer;
            Poll();
            _pollTimer.Tick += (_, _) => Poll();
            _pollTimer.Start();
        }
    }

    private void Poll()
    {
        if (IsDisposed || _tailer == null || !Visible || !IsHandleCreated) return;
        var lines = _tailer.Poll();
        if (lines.Count == 0) return;
        var appended = new StringBuilder();
        foreach (var line in lines) appended.AppendLine(line);

        if (_box.TextLength + appended.Length > MaxChars)
        {
            var combined = _box.Text + appended;
            var keep = combined[Math.Max(0, combined.Length - MaxChars)..];
            var cut = keep.IndexOf('\n');
            _box.Text = cut > 0 ? keep[(cut + 1)..] : keep;
        }
        else _box.AppendText(appended.ToString());
        if (_autoScroll.Checked) { _box.SelectionStart = _box.TextLength; _box.ScrollToCaret(); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _pollTimer.Stop(); _pollTimer.Dispose(); }
        base.Dispose(disposing);
    }
}
