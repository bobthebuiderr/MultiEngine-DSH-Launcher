using System.Diagnostics;

namespace DSHLauncher;

internal sealed class SupervisorForm : Form
{
    private readonly RunningSession _session;
    private readonly LauncherOptions _options;
    private readonly ISessionController _controller;
    private readonly StatusPill _enginePill, _dshPill, _searxPill, _exposurePill, _gpuPill, _uptimePill;
    private readonly ModernTabStrip _tabStrip;
    private readonly Panel _tabHost;
    private readonly List<Control> _pages = [];
    private readonly TextBox _details, _dashboard, _history;
    private readonly Label _dashboardStatus;
    private readonly TerminalControl? _strataTerminal;
    private readonly Label? _monitorStatus;
    private readonly List<LiveLogPanel> _logPanels = [];
    private readonly Label _notice;
    private readonly Button _restartInference, _restartDsh, _probeButton, _benchmarkButton;
    private readonly ToolTip _tips = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private readonly System.Windows.Forms.Timer _uptimeTimer = new() { Interval = 500 };
    private readonly NotifyIcon _trayIcon;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly List<Button> _actionButtons = [];
    private readonly int _historyPageIndex;
    private bool _checking, _busy, _shutdownStarted, _shutdownComplete, _handlersDetached;

    /// <summary>True only after the supervisor has completed its coordinated shutdown.</summary>
    public bool ShutdownCompleted => _shutdownComplete;
    private DateTime _lastAutoProbe = DateTime.Now;

    public SupervisorForm(RunningSession session, LauncherOptions options)
    {
        _session = session; _options = options; _controller = session.Controller;
        UiTheme.ConfigureForm(this, "DSH Multi-Engine — Running", new Size(1120, 740), new Size(900, 600));

        // ---- root layout: header / status / notice / tabs / buttons. Layout containers (not fixed coordinates) so the window
        //      resizes and scales with DPI and font size.
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(20, 12, 20, 14), BackColor = Palette.Background };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 70));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 56));
        Controls.Add(root);

        var header = new Panel { Dock = DockStyle.Fill, BackColor = Palette.Background };
        var title = UiTheme.Label("DSH Supervisor", title: true); title.Location = new Point(0, 2); title.Size = new Size(400, 32);
        var subtitle = UiTheme.Label(session.InferenceStartedByLauncher
            ? (session.SkipSearxng ? "Closing this window stops only the inference server started by this launcher. DSH remains running."
                                   : "Closing this window stops only the inference server started by this launcher. SearXNG and DSH remain running.")
            : "The inference server is externally managed: closing this window will not stop it. DSH remains running.", muted: true);
        subtitle.Location = new Point(0, 38); subtitle.Size = new Size(900, 24); subtitle.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        header.Controls.AddRange([title, subtitle]); root.Controls.Add(header, 0, 0);

        var statusCard = new RoundedCard { Dock = DockStyle.Fill, FillColor = Palette.Surface, BorderColor = Palette.Border, Padding = new Padding(8, 8, 8, 4) };
        var pills = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, BackColor = Palette.Surface, Tag = Palette.Surface };
        var engineName = EngineRegistry.Get(session.Engine).DisplayName;
        _enginePill = Pill(pills, 250, $"{engineName}: checking", Palette.Warning);
        _dshPill = Pill(pills, 170, "DSH: checking", Palette.Warning);
        _searxPill = Pill(pills, 190, session.SkipSearxng ? "SearXNG: skipped" : "SearXNG: checking", session.SkipSearxng ? Palette.Muted : Palette.Warning);
        var exposed = !session.Exposure.IsLoopbackOnly;
        _exposurePill = Pill(pills, 260, exposed ? $"Network: {session.Exposure.Host}" : "API: local only", exposed ? (string.IsNullOrEmpty(session.ApiKey) ? Palette.Danger : Palette.Warning) : Palette.Success);
        _gpuPill = Pill(pills, 240, "GPU: n/a", Palette.Muted); _gpuPill.Visible = false;
        _uptimePill = Pill(pills, 170, "Uptime  00:00:00", Palette.Muted); _uptimePill.ShowDot = false;
        statusCard.Controls.Add(pills); root.Controls.Add(statusCard, 0, 1);

        _notice = new Label { Dock = DockStyle.Fill, AutoSize = false, Height = 0, Visible = false, ForeColor = Palette.Warning, BackColor = Palette.Background, Padding = new Padding(2, 6, 2, 6), Cursor = Cursors.Hand, MinimumSize = new Size(0, 30) };
        _notice.Click += (_, _) => { _notice.Visible = false; };
        root.Controls.Add(_notice, 0, 2);

        var tabCard = new RoundedCard { Dock = DockStyle.Fill, FillColor = Palette.Surface, BorderColor = Palette.Border, Padding = new Padding(4) };
        _tabStrip = new ModernTabStrip { Dock = DockStyle.Top };
        _tabHost = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(12, 14, 20) };
        _tabStrip.SelectedIndexChanged += (_, _) => ShowPage(_tabStrip.SelectedIndex);

        if (session.Engine == InferenceEngine.Strata)
        {
            var monitorPage = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(12, 14, 20) };
            var monitorBar = new Panel { Dock = DockStyle.Top, Height = 40, BackColor = Palette.Surface, Tag = Palette.Surface };
            var restartBtn = UiTheme.Button("Restart Monitor"); restartBtn.Size = new Size(128, 28); restartBtn.Location = new Point(8, 6);
            _monitorStatus = UiTheme.Label("Starting Strata monitor...", muted: true); _monitorStatus.Location = new Point(146, 9); _monitorStatus.Size = new Size(260, 22);
            var hint = UiTheme.Label("Click inside the terminal for keys: 1-7 views · Arrows · Tab · Space freeze · r refresh · t theme · q detach · Ctrl+Shift+V paste", muted: true);
            hint.Location = new Point(416, 9); hint.Size = new Size(600, 22); hint.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            monitorBar.Controls.AddRange([restartBtn, _monitorStatus, hint]);
            _strataTerminal = new TerminalControl { Dock = DockStyle.Fill };
            _strataTerminal.StatusChanged += status => { if (_monitorStatus != null && !IsDisposed) _monitorStatus.Text = "Monitor: " + status; };
            restartBtn.Click += (_, _) => StartStrataMonitor();
            monitorPage.Controls.Add(_strataTerminal); monitorPage.Controls.Add(monitorBar);
            AddPage("Strata Monitor", monitorPage);
        }

        // ---- dashboard
        var dashPage = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(12, 14, 20) };
        var dashBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 46, BackColor = Palette.Surface, Tag = Palette.Surface, Padding = new Padding(8, 6, 8, 0) };
        _probeButton = UiTheme.Button("Run generation probe"); _probeButton.Size = new Size(172, 32);
        _benchmarkButton = UiTheme.Button("Run benchmark"); _benchmarkButton.Size = new Size(132, 32);
        var refreshNow = UiTheme.Button("Refresh now"); refreshNow.Size = new Size(110, 32);
        _dashboardStatus = UiTheme.Label("", muted: true); _dashboardStatus.Size = new Size(420, 28); _dashboardStatus.Margin = new Padding(12, 6, 0, 0); _dashboardStatus.BackColor = Palette.Surface;
        dashBar.Controls.AddRange([_probeButton, _benchmarkButton, refreshNow, _dashboardStatus]);
        _dashboard = ReadOnlyBox(); _dashboard.Text = "Collecting health information...";
        dashPage.Controls.Add(_dashboard); dashPage.Controls.Add(dashBar);
        AddPage("Dashboard", dashPage);
        _probeButton.Click += async (_, _) => await RunProbeAsync(benchmark: false);
        _benchmarkButton.Click += async (_, _) => await RunProbeAsync(benchmark: true);
        refreshNow.Click += async (_, _) => await RefreshStatusAsync();

        var engineTabTitle = session.Engine == InferenceEngine.LlamaCpp ? "llama.cpp Logs" : "Strata Logs";
        var engineSources = new List<(string Label, string Path)>();
        if (!string.IsNullOrWhiteSpace(session.InferenceStdoutLog)) engineSources.Add(("stdout", session.InferenceStdoutLog));
        if (!string.IsNullOrWhiteSpace(session.InferenceStderrLog)) engineSources.Add(("stderr", session.InferenceStderrLog));
        if (engineSources.Count == 0 && !string.IsNullOrWhiteSpace(session.InferenceLog) && File.Exists(session.InferenceLog)) engineSources.Add(("log", session.InferenceLog));
        var engineLogPanel = new LiveLogPanel(engineSources, session.InferenceLog); _logPanels.Add(engineLogPanel);
        AddPage(engineTabTitle, engineLogPanel);

        var dshLogPanel = new LiveLogPanel([("stdout", session.DshStdoutLog), ("stderr", session.DshStderrLog)]); _logPanels.Add(dshLogPanel);
        AddPage("DSH Logs", dshLogPanel);

        var launcherLogPanel = new LiveLogPanel([("launcher", LogService.SupervisorLogPath)]); _logPanels.Add(launcherLogPanel);
        AddPage("Launcher Logs", launcherLogPanel);

        var detailsPage = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(12, 14, 20), Padding = new Padding(10) };
        _details = ReadOnlyBox(); _details.Text = session.Details;
        detailsPage.Controls.Add(_details);
        AddPage("Session Details", detailsPage);

        var historyPage = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(12, 14, 20), Padding = new Padding(10) };
        _history = ReadOnlyBox(); historyPage.Controls.Add(_history);
        _historyPageIndex = _pages.Count;
        AddPage("History", historyPage);

        tabCard.Controls.Add(_tabHost);
        tabCard.Controls.Add(_tabStrip);
        root.Controls.Add(tabCard, 0, 3);
        ShowPage(0);

        // ---- buttons
        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, BackColor = Palette.Background };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var left = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = true, BackColor = Palette.Background, Tag = Palette.Background };
        var open = Action(left, "Open DSH", 112, primary: true);
        var dataBtn = Action(left, "Data folder", 108);
        var logsBtn = Action(left, "Logs folder", 104);
        var copyBtn = Action(left, "Copy endpoint", 124);
        _restartInference = Action(left, "Restart inference", 140);
        _restartDsh = Action(left, "Restart DSH", 112);
        var more = Action(left, "More...", 90);
        var stop = UiTheme.Button("Stop && Exit", danger: true); stop.Size = new Size(128, 38); stop.Margin = new Padding(8, 0, 0, 0);
        bottom.Controls.Add(left, 0, 0); bottom.Controls.Add(stop, 1, 0);
        root.Controls.Add(bottom, 0, 4);

        open.Click += (_, _) => OpenDshUrl();
        // "Open Data Folder" opens the resolved launcher data root, never something reconstructed from the log directory.
        dataBtn.Click += (_, _) => ReportShell(ShellHelper.OpenFolder(_options.Paths.Root, createIfMissing: true));
        logsBtn.Click += (_, _) => ReportShell(ShellHelper.OpenFolder(_options.Paths.LogsDirectory, createIfMissing: true));
        copyBtn.Click += (_, _) => { try { Clipboard.SetText(_session.BaseUrl + "/v1"); _tips.Show("Copied", copyBtn, 0, -30, 1200); } catch (Exception ex) { LogService.For("ui").Debug("Clipboard failed: " + ex.Message); } };
        _restartInference.Click += async (_, _) => await RestartInferenceAsync();
        _restartDsh.Click += async (_, _) => await RestartDshAsync();
        more.Click += (_, _) => ShowMoreMenu(more);
        stop.Click += (_, _) => { Tag = "exit"; Close(); };
        _actionButtons.AddRange([dataBtn, logsBtn, copyBtn, _restartInference, _restartDsh, more, open]);

        var trayMenu = new ContextMenuStrip { BackColor = Palette.Surface, ForeColor = Palette.Text, ShowImageMargin = false };
        trayMenu.Items.Add("Show Supervisor", null, (_, _) => RestoreFromTray());
        trayMenu.Items.Add("Open DSH", null, (_, _) => OpenDshUrl());
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("Stop & Exit", null, (_, _) => { RestoreFromTray(); Tag = "exit"; Close(); });
        _trayIcon = new NotifyIcon { Icon = Icon ?? SystemIcons.Application, Text = "DSH Supervisor", Visible = true, ContextMenuStrip = trayMenu };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
        Resize += OnResizeMinimizeToTray;

        // ---- shutdown plan: the UI contributes its own steps; the orchestrator contributes process termination.
        var shutdown = _controller.Shutdown;
        shutdown.AddStep(ShutdownPhase.StopMonitoring, "stop UI timers", () => OnUi(StopTimers));
        shutdown.AddStep(ShutdownPhase.DetachUiHandlers, "detach UI handlers", () => OnUi(DetachHandlers));
        shutdown.AddStep(ShutdownPhase.DetachUiHandlers, "stop embedded terminal", () => OnUi(() => _strataTerminal?.StopProcess()));
        _controller.Notice += OnControllerNotice;

        FormClosing += OnFormClosing;
        _timer.Tick += async (_, _) => await RefreshStatusAsync();
        Shown += async (_, _) => { if (_strataTerminal != null) StartStrataMonitor(); await RefreshStatusAsync(); _timer.Interval = 3000; };
        _uptimeTimer.Tick += (_, _) => { if (!IsDisposed) _uptimePill.PillText = "Uptime  " + (DateTime.Now - _session.StartedAt).ToString(@"hh\:mm\:ss"); };
        _uptimeTimer.Start();
        _timer.Start();

        UiTheme.Apply(this);
        RestoreDarkMonospaceStyles();
        UpdateRestartButtons();
    }

    // ================================================================== construction helpers

    private static StatusPill Pill(Control parent, int width, string text, Color dot)
    {
        var pill = new StatusPill { Size = new Size(width, 30), PillText = text, DotColor = dot, Margin = new Padding(4, 0, 4, 0) };
        parent.Controls.Add(pill);
        return pill;
    }

    private Button Action(Control parent, string text, int width, bool primary = false)
    {
        var button = UiTheme.Button(text, primary: primary);
        button.Size = new Size(width, 38); button.Margin = new Padding(0, 0, 8, 4);
        parent.Controls.Add(button);
        return button;
    }

    private static TextBox ReadOnlyBox() => new()
    {
        Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
        BackColor = Color.FromArgb(12, 14, 20), ForeColor = Palette.Text, BorderStyle = BorderStyle.None
    };

    private void AddPage(string title, Control page)
    {
        page.Dock = DockStyle.Fill; page.Visible = false;
        _pages.Add(page); _tabHost.Controls.Add(page); _tabStrip.AddTab(title);
    }

    private void ShowPage(int index)
    {
        for (var i = 0; i < _pages.Count; i++) _pages[i].Visible = i == index;
        if (index == _historyPageIndex) RefreshHistory();
    }

    private void RestoreDarkMonospaceStyles()
    {
        var mono = new Font("Consolas", 9F);
        foreach (var box in new[] { _details, _dashboard, _history }) { box.Font = mono; box.BackColor = Color.FromArgb(12, 14, 20); box.BorderStyle = BorderStyle.None; DarkChrome.ApplyDarkScrollbars(box); }
        if (_monitorStatus?.Parent != null)
        {
            _monitorStatus.Parent.BackColor = Palette.Surface;
            foreach (Control mc in _monitorStatus.Parent.Controls) if (mc is Label ml) ml.BackColor = Palette.Surface;
        }
        foreach (var panel in _logPanels)
            foreach (Control child in panel.Controls)
            {
                if (child is TextBox tb) { tb.Font = mono; tb.BackColor = Color.FromArgb(12, 14, 20); tb.BorderStyle = BorderStyle.None; }
                else if (child is Panel bar) { bar.BackColor = Palette.Surface; foreach (Control bc in bar.Controls) if (bc is CheckBox chk) chk.BackColor = Palette.Surface; }
            }
    }

    // ================================================================== Strata monitor

    private void StartStrataMonitor()
    {
        if (_strataTerminal == null) return;
        if (!ConPtyProcess.IsSupported(out var unsupported))
        {
            _strataTerminal.WriteLocalMessage(unsupported + "\r\n");
            if (_monitorStatus != null) _monitorStatus.Text = "Monitor: unsupported on this Windows version";
            return;
        }
        var strataExe = _session.StrataExecutable;
        if (string.IsNullOrWhiteSpace(strataExe) || !File.Exists(strataExe))
        {
            _strataTerminal.WriteLocalMessage("Strata CLI executable path is not available.\r\n");
            if (_monitorStatus != null) _monitorStatus.Text = "Monitor: CLI not found";
            return;
        }
        var strataDir = string.IsNullOrWhiteSpace(_session.StrataDirectory) ? (Path.GetDirectoryName(strataExe) ?? Environment.CurrentDirectory) : _session.StrataDirectory;
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["STRATA_API_KEY"] = _session.ApiKey, ["STRATA_PROFILE_DIR"] = _session.StrataProfileDirectory };
        _strataTerminal.StartProcess(strataExe, ["monitor", "--url", _session.BaseUrl], strataDir, env);
        _strataTerminal.Focus();
    }

    // ================================================================== status refresh

    private async Task RefreshStatusAsync()
    {
        if (_checking || IsDisposed || _shutdownStarted) return;
        _checking = true;
        try
        {
            var snapshot = await _controller.Health.CheckAsync(_lifetime.Token);
            if (IsDisposed || _shutdownStarted) return;
            ApplySnapshot(snapshot);

            // Optional automatic readiness probe: a real one-token generation, because /health can say "ok" while the engine is wedged.
            var interval = _options.GenerationProbeIntervalSeconds;
            if (interval > 0 && !_busy && snapshot.InferenceLiveness.State == HealthState.Healthy && (DateTime.Now - _lastAutoProbe).TotalSeconds >= interval)
            {
                _lastAutoProbe = DateTime.Now;
                await _controller.Health.RunGenerationProbeAsync(1, ct: _lifetime.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { LogService.For("ui").Error("Supervisor status check failed", ex); }
        finally { _checking = false; }
    }

    private void ApplySnapshot(HealthSnapshot s)
    {
        var name = EngineRegistry.Get(_session.Engine).DisplayName;
        var (enginePill, engineColor) = s.InferenceLiveness.State switch
        {
            HealthState.Stopped => ("EXITED", Palette.Danger),
            HealthState.Unhealthy => ("not responding", Palette.Warning),
            _ => s.InferenceReadiness.State switch
            {
                HealthState.Healthy => ("ready", Palette.Success),
                HealthState.Degraded => ("degraded", Palette.Warning),
                _ => ("loading / not ready", Palette.Warning)
            }
        };
        _enginePill.PillText = $"{name}: {enginePill}"; _enginePill.DotColor = engineColor;

        var dshOk = s.Dsh.State == HealthState.Healthy && s.DshProcess.State != HealthState.Stopped;
        _dshPill.PillText = "DSH: " + (s.DshProcess.State == HealthState.Stopped ? "EXITED" : dshOk ? "up" : "not responding");
        _dshPill.DotColor = s.DshProcess.State == HealthState.Stopped ? Palette.Danger : dshOk ? Palette.Success : Palette.Warning;

        if (_session.SkipSearxng) { _searxPill.PillText = "SearXNG: skipped"; _searxPill.DotColor = Palette.Muted; }
        else { _searxPill.PillText = "SearXNG: " + (s.Searxng.State == HealthState.Healthy ? "healthy" : "unavailable"); _searxPill.DotColor = s.Searxng.State == HealthState.Healthy ? Palette.Success : Palette.Warning; }

        if (s.Gpus.Count > 0)
        {
            var g = s.Gpus[0];
            var parts = new List<string>();
            if (g.UtilizationPercent.HasValue) parts.Add($"{g.UtilizationPercent:0}%");
            if (g.VramUsedMb.HasValue && g.VramTotalMb is > 100) parts.Add($"{g.VramUsedMb / 1024:0.0}/{g.VramTotalMb / 1024:0.0} GB");
            else if (g.VramUsedMb.HasValue && g.VramTotalMb == null) parts.Add($"{g.VramUsedMb / 1024:0.0} GB");
            _gpuPill.PillText = "GPU " + string.Join(" · ", parts); _gpuPill.ShowDot = false; _gpuPill.Visible = parts.Count > 0;
        }
        else _gpuPill.Visible = false;

        var text = DashboardText.Format(s, _session.BaseUrl + "/v1", _session.Exposure, !string.IsNullOrEmpty(_session.ApiKey),
            _controller.Supervisor.Snapshot(), BenchmarkService.ReadRecent(_options.Paths.BenchmarkFile, 5), DateTime.Now - _session.StartedAt, _session.ModelId, name);
        if (_dashboard.Text != text) { var scroll = _dashboard.SelectionStart; _dashboard.Text = text; _dashboard.SelectionStart = Math.Min(scroll, _dashboard.TextLength); _dashboard.ScrollToCaret(); }
        UpdateRestartButtons();
    }

    private void UpdateRestartButtons()
    {
        var canInference = _controller.CanRestartInference(out var reason) && !_busy && !_shutdownStarted;
        _restartInference.Enabled = canInference;
        _tips.SetToolTip(_restartInference, canInference ? "Stop and start the inference server this launcher started." : (_busy ? "Another operation is in progress." : reason));
        var dsh = _controller.Supervisor.Find("dsh");
        var canDsh = dsh is { IsOwned: true } && !_busy && !_shutdownStarted;
        _restartDsh.Enabled = canDsh;
        _tips.SetToolTip(_restartDsh, canDsh ? "Stop and start the DSH process this launcher started." : "DSH was not started by this launcher session, so it will not be restarted from here.");
        _probeButton.Enabled = !_busy; _benchmarkButton.Enabled = !_busy;
    }

    // ================================================================== operations

    private async Task RestartInferenceAsync()
    {
        if (!_controller.CanRestartInference(out var reason)) { MessageBox.Show(this, reason, "Restart not available", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        if (MessageBox.Show(this, "Restart the inference server?\r\n\r\nThe model will be unloaded and loaded again. Requests in progress will fail.", "Restart inference", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        await RunBusyAsync("Restarting the inference server...", () => _controller.RestartInferenceAsync(_lifetime.Token));
    }

    private async Task RestartDshAsync()
    {
        if (MessageBox.Show(this, "Restart DSH Web?\r\n\r\nOpen DSH sessions will be disconnected.", "Restart DSH", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        await RunBusyAsync("Restarting DSH...", () => _controller.RestartDshAsync(_lifetime.Token));
    }

    private async Task RunBusyAsync(string message, Func<Task> operation)
    {
        if (_busy || _shutdownStarted) return;
        _busy = true; UpdateRestartButtons(); ShowNotice(message); UseWaitCursor = true;
        try { await operation(); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LogService.For("ui").Error("Operation failed", ex);
            if (!IsDisposed) MessageBox.Show(this, SecretRedactor.Redact(ex.Message), "Operation failed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally { _busy = false; if (!IsDisposed) { UseWaitCursor = false; UpdateRestartButtons(); } }
        await RefreshStatusAsync();
    }

    private async Task RunProbeAsync(bool benchmark)
    {
        if (_busy || _shutdownStarted) return;
        if (benchmark && MessageBox.Show(this, "The benchmark sends a real generation request (about 128 tokens) to the loaded model and records the speed.\r\n\r\nContinue?", "Run benchmark", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        _busy = true; UpdateRestartButtons();
        _dashboardStatus.Text = benchmark ? "Benchmark running..." : "Generation probe running...";
        try
        {
            if (benchmark)
            {
                var record = await BenchmarkService.RunAsync(_controller.Health, EngineRegistry.Get(_session.Engine).DisplayName, _session.ModelId, _options.Paths.BenchmarkFile, _lifetime.Token);
                _dashboardStatus.Text = record.Summary;
            }
            else
            {
                var probe = await _controller.Health.RunGenerationProbeAsync(1, ct: _lifetime.Token);
                _dashboardStatus.Text = probe.Ok ? $"Probe OK: {probe.LatencyMs} ms" : "Probe FAILED: " + probe.Error;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _dashboardStatus.Text = "Failed: " + SecretRedactor.Redact(ex.Message); }
        finally { _busy = false; if (!IsDisposed) UpdateRestartButtons(); }
        await RefreshStatusAsync();
    }

    private void ShowMoreMenu(Control anchor)
    {
        var menu = new ContextMenuStrip { BackColor = Palette.Surface, ForeColor = Palette.Text, ShowImageMargin = false };
        menu.Items.Add("Edit launcher-config.json", null, (_, _) => ReportShell(ShellHelper.OpenFile(_options.Paths.ConfigFile)));
        menu.Items.Add("Export diagnostics bundle...", null, async (_, _) => await ExportDiagnosticsAsync());
        menu.Items.Add("Copy diagnostic summary", null, (_, _) => CopyDiagnostics());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Backup, restore and history...", null, (_, _) => { using var tools = new ToolsForm(_options, _controller, _session); tools.ShowDialog(this); });
        foreach (ToolStripItem item in menu.Items) { item.BackColor = Palette.Surface; item.ForeColor = Palette.Text; }
        menu.Show(anchor, new Point(0, -menu.PreferredSize.Height));
    }

    private async Task ExportDiagnosticsAsync()
    {
        try
        {
            var path = await Task.Run(() => DiagnosticsExporter.Export(_options, _controller, _session));
            ReportShell(ShellHelper.OpenFolder(Path.GetDirectoryName(path)));
            ShowNotice("Diagnostics bundle written: " + path);
        }
        catch (Exception ex) { MessageBox.Show(this, SecretRedactor.Redact(ex.Message), "Could not export diagnostics", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    private void CopyDiagnostics()
    {
        try
        {
            var text = SecretRedactor.Redact(_session.Details + Environment.NewLine + Environment.NewLine + DiagnosticsExporter.DescribeHealth(_controller.Health.Last));
            Clipboard.SetText(text);
            ShowNotice("Diagnostic summary copied to the clipboard (secrets removed).");
        }
        catch (Exception ex) { LogService.For("ui").Debug("Clipboard failed: " + ex.Message); }
    }

    private void RefreshHistory()
    {
        var records = SessionHistory.Read(_options.Paths.SessionHistoryFile, 40);
        _history.Text = records.Count == 0 ? "(no sessions recorded yet)" : string.Join(Environment.NewLine, records.Select(r => r.Kind == "ended"
            ? $"{r.Time:yyyy-MM-dd HH:mm}  ENDED   {r.Engine,-8} {r.Model}  after {TimeSpan.FromSeconds(r.DurationSeconds):hh\\:mm\\:ss}{(r.Restarts > 0 ? $", {r.Restarts} auto-restart(s)" : "")}"
            : r.Success ? $"{r.Time:yyyy-MM-dd HH:mm}  LAUNCH  {r.Engine,-8} {r.Model}  ready in {r.DurationSeconds:0.0}s"
                        : $"{r.Time:yyyy-MM-dd HH:mm}  FAILED  {r.Engine,-8} {r.Model}  at {r.FailedStage}: {r.Error}"));
    }

    // ================================================================== notices / shell

    private void OnControllerNotice(string message)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(() => ShowNotice(message)); } catch (InvalidOperationException) { }
    }

    private void ShowNotice(string message)
    {
        if (IsDisposed) return;
        _notice.Text = $"{DateTime.Now:HH:mm:ss}   {message}      (click to dismiss)";
        _notice.Visible = true;
    }

    private void ReportShell(ShellResult result)
    {
        if (!result.Success) MessageBox.Show(this, result.Message, "DSH Launcher", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    private void OpenDshUrl() => ReportShell(ShellHelper.OpenUrl(_session.DshWebUrl));

    private void RestoreFromTray()
    {
        // Keep this same Form instance alive for the lifetime of the modal session.
        // Calling Hide() on a modal form can make ShowDialog() return, which unwinds
        // the using scope in Program.RunLauncher and causes the supervisor to be
        // constructed again. That looks like a second launcher/supervisor instance.
        ShowInTaskbar = true;
        if (!Visible) Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private void OnResizeMinimizeToTray(object? sender, EventArgs e)
    {
        if (WindowState == FormWindowState.Minimized)
        {
            // Do not Hide() a modal form: keep its modal message loop and the owning
            // controller/process handles alive. Removing it from the taskbar while
            // minimized gives the requested notification-area-only presentation.
            ShowInTaskbar = false;
            _trayIcon.Visible = true;
        }
    }

    // ================================================================== shutdown

    private void OnUi(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { if (InvokeRequired) Invoke(action); else action(); } catch (ObjectDisposedException) { } catch (InvalidOperationException) { }
    }

    private void StopTimers() { _timer.Stop(); _uptimeTimer.Stop(); try { _lifetime.Cancel(); } catch { } }

    private void DetachHandlers()
    {
        if (_handlersDetached) return;
        _handlersDetached = true;
        _controller.Notice -= OnControllerNotice;
        Resize -= OnResizeMinimizeToTray;
        foreach (var button in _actionButtons) button.Enabled = false;
    }

    private async void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        var explicitExit = Tag as string == "exit";
        LogService.For("ui").Warn($"Supervisor FormClosing received. CloseReason={e.CloseReason}; explicitExit={explicitExit}; shutdownStarted={_shutdownStarted}; shutdownComplete={_shutdownComplete}.");
        if (_shutdownComplete) return;
        if (_shutdownStarted) { e.Cancel = true; return; }

        // Closing the dashboard is a presentation-layer action, not a process-lifecycle action.
        // Keep the owning application/controller and its process handles alive in the tray.
        // Only the explicit Stop & Exit command may request an ordinary shutdown.
        if (!explicitExit && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            // Do not call Hide() here. This form is displayed with ShowDialog(); hiding
            // a modal form can end the modal loop, return from ShowDialog(), dispose this
            // form, and make Program construct another SupervisorForm. Keep the original
            // form minimized and remove its taskbar button instead.
            ShowInTaskbar = false;
            WindowState = FormWindowState.Minimized;
            _trayIcon.Visible = true;
            LogService.For("ui").Info("Supervisor minimized to the notification area without ending its modal lifetime; the existing launcher process and managed services remain active.");
            return;
        }

        if (!explicitExit && e.CloseReason != CloseReason.WindowsShutDown)
        {
            e.Cancel = true;
            LogService.For("ui").Error($"Blocked unexpected supervisor close request ({e.CloseReason}); managed processes remain active.");
            return;
        }

        // Windows shutdown is a legitimate lifecycle event. Run the same ordered cleanup;
        // do not bypass the coordinator merely because Windows initiated the close.

        // Shut down asynchronously so the window stays responsive while processes are asked to stop and then forced.
        e.Cancel = true;
        _shutdownStarted = true;
        UseWaitCursor = true;
        ShowNotice("Shutting down: stopping what this launcher started...");
        foreach (var button in _actionButtons) button.Enabled = false;
        try { await _controller.Shutdown.RunAsync(explicitExit ? "user requested Stop & Exit" : "Windows shutdown"); }
        catch (Exception ex) { LogService.For("ui").Error("Shutdown failed", ex); }
        _shutdownComplete = true;
        if (!IsDisposed) BeginInvoke(Close);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _trayIcon.Visible = false; _trayIcon.Dispose();
        _uptimeTimer.Stop(); _uptimeTimer.Dispose(); _timer.Stop(); _timer.Dispose();
        _strataTerminal?.StopProcess();
        _tips.Dispose(); _lifetime.Dispose();
        base.OnFormClosed(e);
    }
}
