using System.Diagnostics;
using System.Text.RegularExpressions;

namespace DSHLauncher;

internal sealed class EngineSelectionForm : Form
{
    private readonly EngineOptionCard _llamaCard;
    private readonly EngineOptionCard _strataCard;
    private InferenceEngine _selected = InferenceEngine.LlamaCpp;
    public InferenceEngine SelectedEngine => _selected;

    public EngineSelectionForm()
    {
        UiTheme.ConfigureForm(this, "DSH Multi-Engine — Choose engine", new Size(660, 385));
        ClientSize = new Size(644, 344);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;

        var title = UiTheme.Label("Choose inference engine", title: true);
        title.Location = new Point(28, 22); title.Size = new Size(600, 34); Controls.Add(title);
        var subtitle = UiTheme.Label("Select the local backend that will serve the model to your DSH profile.", muted: true);
        subtitle.Location = new Point(28, 58); subtitle.Size = new Size(600, 24); Controls.Add(subtitle);

        _llamaCard = new EngineOptionCard { Location = new Point(28, 100), Size = new Size(588, 76), TitleText = "llama.cpp", DescriptionText = "Direct GGUF model file with custom llama-server arguments", BadgeText = "GGUF", Selected = true };
        _strataCard = new EngineOptionCard { Location = new Point(28, 188), Size = new Size(588, 76), TitleText = "Strata Terminal", DescriptionText = "Saved Strata serving profile with embedded interactive monitor", BadgeText = "PROFILES", Selected = false };

        _llamaCard.Click += (_, _) => SelectEngine(InferenceEngine.LlamaCpp);
        _strataCard.Click += (_, _) => SelectEngine(InferenceEngine.Strata);
        _llamaCard.DoubleClick += (_, _) => { SelectEngine(InferenceEngine.LlamaCpp); DialogResult = DialogResult.OK; Close(); };
        _strataCard.DoubleClick += (_, _) => { SelectEngine(InferenceEngine.Strata); DialogResult = DialogResult.OK; Close(); };
        Controls.Add(_llamaCard); Controls.Add(_strataCard);

        var ok = UiTheme.Button("Continue", primary: true); ok.Location = new Point(372, 288); ok.Size = new Size(120, 38); ok.DialogResult = DialogResult.OK;
        var cancel = UiTheme.Button("Cancel"); cancel.Location = new Point(504, 288); cancel.Size = new Size(112, 38); cancel.DialogResult = DialogResult.Cancel;
        Controls.Add(ok); Controls.Add(cancel); AcceptButton = ok; CancelButton = cancel;
        UiTheme.Apply(this);
    }

    private void SelectEngine(InferenceEngine engine)
    {
        _selected = engine;
        _llamaCard.Selected = engine == InferenceEngine.LlamaCpp;
        _strataCard.Selected = engine == InferenceEngine.Strata;
    }
}

internal sealed class ModelChoice
{
    public required FileInfo File { get; init; }
    public required string RelativePath { get; init; }
    public override string ToString() => $"{RelativePath}    ({File.Length / (double)(1024L * 1024 * 1024):N1} GB)";
}

internal sealed class LaunchConfigurationForm : Form
{
    private readonly LauncherOptions _options;
    private readonly InferenceEngine _engine;
    private readonly List<ModelChoice> _models;
    private readonly string _lastModel;
    private readonly List<StrataProfileChoice> _strataProfiles;
    private readonly string _lastStrataProfile;
    private readonly List<string> _recentFolders;
    private readonly ModernComboBox _modelCombo = new();
    private readonly ModernComboBox _strataProfileCombo = new();
    private readonly TextBox _folderBox = new();
    private readonly ModernCheckBox _restart = new() { Text = "Restart an existing inference server if needed" };
    private readonly ModernCheckBox _update = new() { Text = "Update DSH to the latest release before launching" };
    private readonly ModernCheckBox _skipSearxng = new() { Text = "Skip SearXNG (run without local search server)" };

    public LaunchRequest? Request { get; private set; }

    public LaunchConfigurationForm(LauncherOptions options, InferenceEngine engine, List<ModelChoice> models,
        string lastModel, List<StrataProfileChoice> strataProfiles, string lastStrataProfile, IEnumerable<string> recentFolders, string? defaultFolder = null,
        bool defaultRestart = false, bool defaultUpdate = false, bool defaultSkipSearxng = false)
    {
        _options = options; _engine = engine; _models = models; _lastModel = lastModel; _strataProfiles = strataProfiles; _lastStrataProfile = lastStrataProfile;
        _recentFolders = recentFolders.ToList();
        UiTheme.ConfigureForm(this, "DSH Multi-Engine — Launcher", engine == InferenceEngine.LlamaCpp ? new Size(760, 550) : new Size(760, 495), new Size(660, 470));

        var title = UiTheme.Label(engine == InferenceEngine.LlamaCpp ? "Launch DSH with llama.cpp" : "Launch DSH with Strata", title: true);
        title.Location = new Point(24, 18); title.Size = new Size(700, 34); Controls.Add(title);
        var sub = UiTheme.Label(engine == InferenceEngine.LlamaCpp
            ? "Choose a GGUF model and DSH workspace. The launcher supervises llama-server, SearXNG and DSH Web."
            : "Choose a saved Strata serving profile. Its model, context and engine settings remain defined by Strata.", muted: true);
        sub.Location = new Point(24, 55); sub.Size = new Size(700, 32); Controls.Add(sub);

        var y = 100;
        if (engine == InferenceEngine.LlamaCpp)
        {
            var modelLabel = UiTheme.Label("Model (.gguf)"); modelLabel.Location = new Point(24, y); modelLabel.Size = new Size(500, 20); Controls.Add(modelLabel);
            _modelCombo.Location = new Point(24, y + 24); _modelCombo.Size = new Size(700, 31);
            foreach (var m in models) _modelCombo.Items.Add(m);
            if (models.Count > 0)
            {
                var selected = models.FindIndex(m => m.RelativePath.Equals(lastModel, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(options.DefaultModelName))
                {
                    var byName = models.FindIndex(m => m.File.Name.Equals(options.DefaultModelName, StringComparison.OrdinalIgnoreCase));
                    if (byName >= 0) selected = byName;
                }
                _modelCombo.SelectedIndex = selected >= 0 ? selected : 0;
            }
            Controls.Add(_modelCombo);
        }
        else
        {
            var profileLabel = UiTheme.Label("Saved Strata profile"); profileLabel.Location = new Point(24, y); profileLabel.Size = new Size(500, 20); Controls.Add(profileLabel);
            _strataProfileCombo.Location = new Point(24, y + 24); _strataProfileCombo.Size = new Size(700, 31);
            foreach (var profile in _strataProfiles) _strataProfileCombo.Items.Add(profile);
            var profileIndex = _strataProfiles.FindIndex(p => p.Name.Equals(_lastStrataProfile, StringComparison.OrdinalIgnoreCase));
            if (_strataProfileCombo.Items.Count > 0) _strataProfileCombo.SelectedIndex = profileIndex >= 0 ? profileIndex : 0;
            Controls.Add(_strataProfileCombo);
            var hint = UiTheme.Label("The selected profile supplies the model, context, GPU placement and other Strata settings. The launcher does not rebuild or overwrite it.", muted: true);
            hint.Location = new Point(24, y + 66); hint.Size = new Size(700, 42); Controls.Add(hint);
        }

        var folderY = engine == InferenceEngine.LlamaCpp ? 174 : 220;
        var folderLabel = UiTheme.Label("DSH workspace folder (optional)"); folderLabel.Location = new Point(24, folderY); folderLabel.Size = new Size(400, 20); Controls.Add(folderLabel);
        _folderBox.Location = new Point(24, folderY + 25); _folderBox.Size = new Size(498, 30);
        _folderBox.Text = defaultFolder ?? _recentFolders.FirstOrDefault() ?? "";
        Controls.Add(_folderBox);
        var browse = UiTheme.Button("Browse..."); browse.Location = new Point(532, folderY + 23); browse.Size = new Size(92, 34);
        browse.Click += (_, _) => BrowseFolder(); Controls.Add(browse);
        var recentBtn = UiTheme.Button("Recent"); recentBtn.Location = new Point(632, folderY + 23); recentBtn.Size = new Size(92, 34);
        recentBtn.Enabled = _recentFolders.Count > 0;
        recentBtn.Click += (_, _) => ShowRecentFoldersMenu(recentBtn);
        Controls.Add(recentBtn);

        var checkY = folderY + 73;
        _restart.Text = engine == InferenceEngine.LlamaCpp ? "Restart llama-server even if it is already running" : "Require a fresh Strata start (an existing server will not be terminated)";
        _restart.Location = new Point(24, checkY); _restart.Size = new Size(600, 24); _restart.Checked = defaultRestart; Controls.Add(_restart);
        _update.Location = new Point(24, checkY + 30); _update.Size = new Size(600, 24); _update.Checked = defaultUpdate; Controls.Add(_update);
        _skipSearxng.Location = new Point(24, checkY + 60); _skipSearxng.Size = new Size(600, 24); _skipSearxng.Checked = defaultSkipSearxng; Controls.Add(_skipSearxng);

        var btnY = ClientSize.Height - 56;
        var back = UiTheme.Button("Back"); back.Location = new Point(386, btnY); back.Size = new Size(100, 38); back.Anchor = AnchorStyles.Right | AnchorStyles.Bottom; back.DialogResult = DialogResult.Retry;
        var cancel = UiTheme.Button("Cancel"); cancel.Location = new Point(496, btnY); cancel.Size = new Size(104, 38); cancel.Anchor = AnchorStyles.Right | AnchorStyles.Bottom; cancel.DialogResult = DialogResult.Cancel;
        var launch = UiTheme.Button("Continue", primary: true); launch.Location = new Point(610, btnY); launch.Size = new Size(114, 38); launch.Anchor = AnchorStyles.Right | AnchorStyles.Bottom;
        launch.Click += (_, _) => AcceptRequest();
        Controls.AddRange([back, cancel, launch]); AcceptButton = launch; CancelButton = cancel;
        UiTheme.Apply(this);
    }

    private void BrowseFolder()
    {
        using var dialog = new FolderBrowserDialog { Description = "Select the DSH workspace folder", ShowNewFolderButton = true };
        if (Directory.Exists(_folderBox.Text)) dialog.SelectedPath = _folderBox.Text;
        if (dialog.ShowDialog(this) == DialogResult.OK) _folderBox.Text = dialog.SelectedPath;
    }
    private void ShowRecentFoldersMenu(Control anchor)
    {
        var menu = new ContextMenuStrip { BackColor = Palette.Surface, ForeColor = Palette.Text, ShowImageMargin = false };
        foreach (var path in _recentFolders)
        {
            var p = path;
            var item = new ToolStripMenuItem(p) { BackColor = Palette.Surface, ForeColor = Palette.Text };
            item.Click += (_, _) => _folderBox.Text = p;
            menu.Items.Add(item);
        }
        menu.Show(anchor, new Point(0, anchor.Height));
    }

    private void AcceptRequest()
    {
        var folder = _folderBox.Text.Trim();
        if (folder.Length > 0 && !Directory.Exists(folder))
        {
            MessageBox.Show(this, $"The workspace folder does not exist:\r\n{folder}", "Invalid workspace", MessageBoxButtons.OK, MessageBoxIcon.Warning); return;
        }
        if (_engine == InferenceEngine.Strata && _strataProfileCombo.SelectedItem is not StrataProfileChoice)
        {
            MessageBox.Show(this, "No valid Strata profile is selected. Create or repair a saved profile in Strata, then reopen the launcher.", "Profile required", MessageBoxButtons.OK, MessageBoxIcon.Warning); return;
        }
        else if (_engine == InferenceEngine.LlamaCpp && (_models.Count == 0 || _modelCombo.SelectedItem is not ModelChoice))
        {
            MessageBox.Show(this, $"No .gguf models were found in:\r\n{_options.ModelDirectory}", "No models", MessageBoxButtons.OK, MessageBoxIcon.Warning); return;
        }
        var model = _engine == InferenceEngine.LlamaCpp ? (ModelChoice)_modelCombo.SelectedItem! : null;
        var modelId = _engine == InferenceEngine.LlamaCpp
            ? RegexReplaceAlias(Path.GetFileNameWithoutExtension(model!.File.Name))
            : "";
        var strataProfile = _engine == InferenceEngine.Strata ? (StrataProfileChoice)_strataProfileCombo.SelectedItem! : null;
        var workspace = "";
        if (folder.Length > 0)
        {
            var fullPath = Path.GetFullPath(folder);
            var pathRoot = Path.GetPathRoot(fullPath);
            workspace = !string.IsNullOrEmpty(pathRoot) &&
                        fullPath.Equals(pathRoot, StringComparison.OrdinalIgnoreCase)
                ? pathRoot
                : fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        Request = new LaunchRequest
        {
            Engine = _engine,
            ModelPath = model?.File.FullName ?? "",
            ModelId = modelId,
            ModelAlias = modelId,
            StrataProfileName = strataProfile?.Name ?? "",
            Workspace = workspace,
            ForceRestart = _restart.Checked,
            UpdateDsh = _update.Checked,
            SkipSearxng = _skipSearxng.Checked
        };
        DialogResult = DialogResult.OK;
        Close();
    }

    private static string RegexReplaceAlias(string value) => System.Text.RegularExpressions.Regex.Replace(value, "[^A-Za-z0-9._-]", "-");
}

internal sealed class LaunchSettingsForm : Form
{
    private readonly string _argsPath;
    private readonly string _envPath;
    private readonly ModernTabStrip _tabStrip;
    private readonly Panel _tabHost;
    private readonly List<Control> _pages = [];
    private readonly TextBox _args = new() { Multiline = true, ReadOnly = false, AcceptsReturn = true, ScrollBars = ScrollBars.Both, WordWrap = false };
    private readonly TextBox _env = new() { Multiline = true, ReadOnly = false, AcceptsReturn = true, ScrollBars = ScrollBars.Both, WordWrap = false };
    public string ServerArgumentsText { get; private set; }
    public string DshEnvironmentText { get; private set; }

    public LaunchSettingsForm(string engineName, string argsText, string envText, string argsPath, string envPath)
    {
        _argsPath = argsPath; _envPath = envPath; ServerArgumentsText = argsText; DshEnvironmentText = envText;
        UiTheme.ConfigureForm(this, "DSH Multi-Engine — Launch settings", new Size(780, 560), new Size(680, 480));
        ClientSize = new Size(764, 526);

        var title = UiTheme.Label("Launch settings", title: true);
        title.Location = new Point(24, 18); title.Size = new Size(720, 34); Controls.Add(title);
        var sub = UiTheme.Label("Review or edit the settings directly below, or open the configuration files in Notepad.", muted: true);
        sub.Location = new Point(24, 54); sub.Size = new Size(720, 24); Controls.Add(sub);

        var tabCard = new RoundedCard
        {
            Location = new Point(24, 90),
            Size = new Size(716, 366),
            FillColor = Palette.Surface,
            BorderColor = Palette.Border,
            Padding = new Padding(4),
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
        };
        _tabStrip = new ModernTabStrip { Dock = DockStyle.Top };
        _tabHost = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(12, 14, 20), Padding = new Padding(8) };
        _tabStrip.SelectedIndexChanged += (_, _) => ShowPage(_tabStrip.SelectedIndex);

        _args.Dock = DockStyle.Fill; _args.Text = argsText; _args.BackColor = Color.FromArgb(12, 14, 20); _args.ForeColor = Palette.Text; _args.BorderStyle = BorderStyle.None;
        _env.Dock = DockStyle.Fill; _env.Text = envText; _env.BackColor = Color.FromArgb(12, 14, 20); _env.ForeColor = Palette.Text; _env.BorderStyle = BorderStyle.None;
        DarkChrome.ApplyDarkScrollbars(_args);
        DarkChrome.ApplyDarkScrollbars(_env);

        AddPage(engineName + " arguments", _args);
        AddPage("DSH environment", _env);
        tabCard.Controls.Add(_tabHost);
        tabCard.Controls.Add(_tabStrip);
        Controls.Add(tabCard);
        ShowPage(0);

        var editArgs = UiTheme.Button("Edit in Notepad"); editArgs.Location = new Point(24, 470); editArgs.Size = new Size(134, 38); editArgs.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        var editEnv = UiTheme.Button("Edit DSH env"); editEnv.Location = new Point(168, 470); editEnv.Size = new Size(124, 38); editEnv.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        var back = UiTheme.Button("Back"); back.Location = new Point(404, 470); back.Size = new Size(100, 38); back.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
        var cancel = UiTheme.Button("Cancel"); cancel.Location = new Point(514, 470); cancel.Size = new Size(104, 38); cancel.Anchor = AnchorStyles.Bottom | AnchorStyles.Right; cancel.DialogResult = DialogResult.Cancel;
        var cont = UiTheme.Button("Continue", primary: true); cont.Location = new Point(628, 470); cont.Size = new Size(112, 38); cont.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;

        editArgs.Click += (_, _) => EditArgs();
        editEnv.Click += (_, _) => EditEnv();
        back.Click += (_, _) => { if (SaveAndValidate()) { DialogResult = DialogResult.Retry; Close(); } };
        cont.Click += (_, _) => { if (SaveAndValidate()) { DialogResult = DialogResult.OK; Close(); } };
        Controls.AddRange([editArgs, editEnv, back, cancel, cont]);
        AcceptButton = cont; CancelButton = cancel;

        UiTheme.Apply(this);
        var mono = new Font("Consolas", 9F);
        _args.Font = mono; _args.BackColor = Color.FromArgb(12, 14, 20); _args.BorderStyle = BorderStyle.None;
        _env.Font = mono; _env.BackColor = Color.FromArgb(12, 14, 20); _env.BorderStyle = BorderStyle.None;
        Shown += (_, _) => { _args.SelectionLength = 0; _args.SelectionStart = 0; _env.SelectionLength = 0; _env.SelectionStart = 0; ActiveControl = cont; };
    }

    private void AddPage(string title, Control page)
    {
        page.Dock = DockStyle.Fill; page.Visible = false;
        _pages.Add(page); _tabHost.Controls.Add(page); _tabStrip.AddTab(title);
    }

    private void ShowPage(int index)
    {
        for (var i = 0; i < _pages.Count; i++) _pages[i].Visible = i == index;
    }

    private void EditArgs()
    {
        var text = ExternalEditor.EditInNotepad(_args.Text, "Editing inference engine arguments");
        if (text == null) { DialogResult = DialogResult.Cancel; Close(); return; }
        _args.Text = text; ServerArgumentsText = text; ConfigStore.Save(_argsPath, text);
    }
    private void EditEnv()
    {
        var text = ExternalEditor.EditInNotepad(_env.Text, "Editing DSH environment");
        if (text == null) { DialogResult = DialogResult.Cancel; Close(); return; }
        _env.Text = text; DshEnvironmentText = text; ConfigStore.Save(_envPath, text);
    }
    private bool SaveAndValidate()
    {
        try
        {
            TextParsing.ParseEnvironment(_env.Text);
            if (TextParsing.ParseArguments(_args.Text).Any(x => x.Contains('\0'))) throw new FormatException("Argument contains a null character.");
            ConfigStore.Save(_argsPath, _args.Text); ConfigStore.Save(_envPath, _env.Text);
            ServerArgumentsText = _args.Text; DshEnvironmentText = _env.Text;
            return true;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Invalid launch settings", MessageBoxButtons.OK, MessageBoxIcon.Warning); return false; }
    }
}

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
    private readonly Dictionary<string, (string Label, long Offset)> _trackedFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly DateTime _startedAtUtc = DateTime.UtcNow.AddSeconds(-2);
    private readonly string _logDir;
    private bool _expanded;

    public RunningSession? Session { get; private set; }
    public Exception? Failure { get; private set; }

    public StartupProgressForm(Func<Action<string>, Task<RunningSession>> start, Action cancel)
    {
        _start = start; _cancel = cancel;
        _logDir = Path.GetDirectoryName(LogService.SupervisorLogPath) ?? "";

        UiTheme.ConfigureForm(this, "DSH Multi-Engine — Starting", new Size(660, 230));
        ClientSize = new Size(644, CollapsedClientHeight);
        ControlBox = false; FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;

        var title = UiTheme.Label("Starting DSH services", title: true); title.Location = new Point(28, 20); title.Size = new Size(588, 32); Controls.Add(title);
        _status = UiTheme.Label("Starting...", muted: true); _status.Location = new Point(28, 56); _status.Size = new Size(588, 36); Controls.Add(_status);
        _progress = new ModernProgressBar { Location = new Point(28, 104), Size = new Size(588, 8) }; Controls.Add(_progress);

        _toggleLogsButton = UiTheme.Button("Show more"); _toggleLogsButton.Location = new Point(28, 134); _toggleLogsButton.Size = new Size(118, 36);
        _toggleLogsButton.Click += (_, _) => ToggleLogsDrawer(); Controls.Add(_toggleLogsButton);

        _cancelButton = UiTheme.Button("Cancel"); _cancelButton.Location = new Point(512, 134); _cancelButton.Size = new Size(104, 36);
        _cancelButton.Click += (_, _) => { _cancelButton.Enabled = false; _status.Text = "Cancelling startup and cleaning up the owned process..."; _cancel(); };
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
        ClientSize = new Size(ClientSize.Width, _expanded ? ExpandedClientHeight : CollapsedClientHeight);
        if (_expanded) { PollStartupLogs(); _liveLogBox.SelectionStart = _liveLogBox.TextLength; _liveLogBox.ScrollToCaret(); }
    }

    private void InitializeLogTracking()
    {
        var supLog = LogService.SupervisorLogPath;
        if (!string.IsNullOrWhiteSpace(supLog) && File.Exists(supLog))
            try { var len = new FileInfo(supLog).Length; _trackedFiles[supLog] = ("launcher", Math.Max(0, len - 2048)); } catch { }
    }

    private void PollStartupLogs()
    {
        if (IsDisposed) return;
        if (!string.IsNullOrWhiteSpace(_logDir) && Directory.Exists(_logDir))
        {
            try
            {
                foreach (var pattern in new[] { "strata-server-*.log", "llama-server-*.log", "dsh-server-*.log" })
                    foreach (var file in Directory.GetFiles(_logDir, pattern))
                    {
                        if (_trackedFiles.ContainsKey(file)) continue;
                        var info = new FileInfo(file);
                        if (info.LastWriteTimeUtc >= _startedAtUtc)
                        {
                            var label = info.Name.StartsWith("dsh-server-", StringComparison.OrdinalIgnoreCase) ? "dsh"
                                : info.Name.StartsWith("strata-server-", StringComparison.OrdinalIgnoreCase) ? "strata" : "llama";
                            _trackedFiles[file] = (label, 0);
                        }
                    }
            }
            catch { }
        }

        var appended = new System.Text.StringBuilder();
        foreach (var path in _trackedFiles.Keys.ToList())
        {
            var (label, offset) = _trackedFiles[path];
            try
            {
                if (!File.Exists(path)) continue;
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length < offset) offset = 0;
                if (stream.Length == offset) continue;
                stream.Seek(offset, SeekOrigin.Begin);
                using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                var chunk = reader.ReadToEnd();
                _trackedFiles[path] = (label, stream.Position);
                if (string.IsNullOrEmpty(chunk)) continue;
                foreach (var line in chunk.Split(["\r\n", "\n"], StringSplitOptions.None))
                {
                    if (line.Length == 0) continue;
                    appended.Append('[').Append(label).Append("] ").AppendLine(line);
                }
            }
            catch { }
        }
        if (appended.Length == 0) return;
        if (_liveLogBox.TextLength + appended.Length > MaxLogChars)
        {
            var combined = _liveLogBox.Text + appended;
            var keep = combined.Substring(Math.Max(0, combined.Length - MaxLogChars));
            var cut = keep.IndexOf('\n');
            _liveLogBox.Text = cut > 0 ? keep[(cut + 1)..] : keep;
        }
        else _liveLogBox.AppendText(appended.ToString());
        if (_expanded) { _liveLogBox.SelectionStart = _liveLogBox.TextLength; _liveLogBox.ScrollToCaret(); }
    }

    protected override void OnFormClosed(FormClosedEventArgs e) { _logTimer.Stop(); _logTimer.Dispose(); base.OnFormClosed(e); }
}

internal sealed class SupervisorForm : Form
{
    private readonly RunningSession _session;
    private readonly LauncherOptions _options;
    private readonly StatusPill _enginePill;
    private readonly StatusPill _searxPill;
    private readonly StatusPill _uptimePill;
    private readonly ModernTabStrip _tabStrip;
    private readonly Panel _tabHost;
    private readonly List<Control> _pages = [];
    private readonly TextBox _details;
    private readonly TerminalControl? _strataTerminal;
    private readonly Label? _monitorStatus;
    private readonly List<LiveLogPanel> _logPanels = [];
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 900 };
    private readonly System.Windows.Forms.Timer _uptimeTimer = new() { Interval = 500 };
    private readonly NotifyIcon _trayIcon;
    private bool _checking;

    public SupervisorForm(RunningSession session, LauncherOptions options)
    {
        _session = session; _options = options;
        UiTheme.ConfigureForm(this, "DSH Multi-Engine — Running", new Size(1120, 740), new Size(860, 580));

        var title = UiTheme.Label("DSH Supervisor", title: true); title.Location = new Point(24, 16); title.Size = new Size(400, 32); Controls.Add(title);
        var subtitle = UiTheme.Label(session.SkipSearxng ? "Closing this window stops only the inference server started by this launcher. DSH remains running." : "Closing this window stops only the inference server started by this launcher. SearXNG and DSH remain running.", muted: true);
        subtitle.Location = new Point(24, 50); subtitle.Size = new Size(960, 22); subtitle.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right; Controls.Add(subtitle);

        var statusCard = new RoundedCard { Location = new Point(24, 82), Size = new Size(1056, 52), FillColor = Palette.Surface, BorderColor = Palette.Border, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
        _enginePill = new StatusPill { Location = new Point(12, 11), Size = new Size(240, 30), PillText = session.Engine == InferenceEngine.LlamaCpp ? "llama.cpp: checking" : "Strata: checking", DotColor = Palette.Warning };
        _searxPill = new StatusPill { Location = new Point(264, 11), Size = new Size(210, 30), PillText = session.SkipSearxng ? "SearXNG: skipped" : "SearXNG: checking", DotColor = session.SkipSearxng ? Palette.Muted : Palette.Warning };
        _uptimePill = new StatusPill { Location = new Point(486, 11), Size = new Size(180, 30), PillText = "Uptime  00:00:00", ShowDot = false };
        statusCard.Controls.AddRange([_enginePill, _searxPill, _uptimePill]); Controls.Add(statusCard);

        var tabCard = new RoundedCard { Location = new Point(24, 146), Size = new Size(1056, 506), FillColor = Palette.Surface, BorderColor = Palette.Border, Padding = new Padding(4), Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right };
        _tabStrip = new ModernTabStrip { Dock = DockStyle.Top };
        _tabHost = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(12, 14, 20) };
        _tabStrip.SelectedIndexChanged += (_, _) => ShowPage(_tabStrip.SelectedIndex);

        if (session.Engine == InferenceEngine.Strata)
        {
            var monitorPage = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(12, 14, 20) };
            var monitorBar = new Panel { Dock = DockStyle.Top, Height = 40, BackColor = Palette.Surface, Tag = Palette.Surface };
            var restartBtn = UiTheme.Button("Restart Monitor"); restartBtn.Size = new Size(128, 28); restartBtn.Location = new Point(8, 6);
            _monitorStatus = UiTheme.Label("Starting Strata monitor...", muted: true); _monitorStatus.Location = new Point(146, 9); _monitorStatus.Size = new Size(200, 22);
            var hint = UiTheme.Label("Click inside terminal for keys: 1-7 views · Arrows · Tab · Space freeze · r refresh · t theme · q detach", muted: true);
            hint.Location = new Point(356, 9); hint.Size = new Size(660, 22); hint.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            monitorBar.Controls.AddRange([restartBtn, _monitorStatus, hint]);
            _strataTerminal = new TerminalControl { Dock = DockStyle.Fill };
            _strataTerminal.StatusChanged += status => { if (_monitorStatus != null && !IsDisposed) _monitorStatus.Text = "Monitor: " + status; };
            restartBtn.Click += (_, _) => StartStrataMonitor();
            monitorPage.Controls.Add(_strataTerminal); monitorPage.Controls.Add(monitorBar);
            AddPage("Strata Monitor", monitorPage);
        }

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
        _details = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Text = session.Details, BackColor = Color.FromArgb(12, 14, 20), ForeColor = Palette.Text, BorderStyle = BorderStyle.None };
        DarkChrome.ApplyDarkScrollbars(_details);
        detailsPage.Controls.Add(_details);
        AddPage("Session Details", detailsPage);

        tabCard.Controls.Add(_tabHost);
        tabCard.Controls.Add(_tabStrip);
        Controls.Add(tabCard);
        ShowPage(0);

        var open = UiTheme.Button("Open DSH", primary: true); open.Location = new Point(24, 666); open.Size = new Size(124, 38); open.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        var dataBtn = UiTheme.Button("Open Data Folder"); dataBtn.Location = new Point(160, 666); dataBtn.Size = new Size(152, 38); dataBtn.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        var stop = UiTheme.Button("Stop && Exit", danger: true); stop.Location = new Point(952, 666); stop.Size = new Size(128, 38); stop.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;

        var dataFolder = Path.GetDirectoryName(_options.LogDirectory) ?? _options.LogDirectory;
        open.Click += (_, _) => OpenDshUrl();
        dataBtn.Click += (_, _) => { try { var explorer = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "explorer.exe")) { UseShellExecute = false }; explorer.ArgumentList.Add(dataFolder); Process.Start(explorer); } catch (Exception ex) { MessageBox.Show(this, ex.Message, "Could not open data folder", MessageBoxButtons.OK, MessageBoxIcon.Error); } };
        stop.Click += (_, _) => { Tag = "exit"; Close(); };
        Controls.AddRange([open, dataBtn, stop]);

        var trayMenu = new ContextMenuStrip { BackColor = Palette.Surface, ForeColor = Palette.Text, ShowImageMargin = false };
        trayMenu.Items.Add("Show Supervisor", null, (_, _) => RestoreFromTray());
        trayMenu.Items.Add("Open DSH", null, (_, _) => OpenDshUrl());
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("Stop & Exit", null, (_, _) => { RestoreFromTray(); Tag = "exit"; Close(); });
        _trayIcon = new NotifyIcon { Icon = Icon ?? SystemIcons.Application, Text = "DSH Supervisor", Visible = true, ContextMenuStrip = trayMenu };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
        Resize += (_, _) => { if (WindowState == FormWindowState.Minimized) { Hide(); ShowInTaskbar = false; } };

        FormClosing += OnFormClosing;
        _timer.Tick += async (_, _) => await RefreshStatusAsync();
        Shown += async (_, _) => { if (_strataTerminal != null) StartStrataMonitor(); await RefreshStatusAsync(); };
        _uptimeTimer.Tick += (_, _) => { if (!IsDisposed) _uptimePill.PillText = "Uptime  " + (DateTime.Now - _session.StartedAt).ToString(@"hh\:mm\:ss"); };
        _uptimeTimer.Start();
        _timer.Start();

        UiTheme.Apply(this);
        RestoreDarkMonospaceStyles();
    }

    private void AddPage(string title, Control page)
    {
        page.Dock = DockStyle.Fill;
        page.Visible = false;
        _pages.Add(page);
        _tabHost.Controls.Add(page);
        _tabStrip.AddTab(title);
    }

    private void ShowPage(int index)
    {
        for (var i = 0; i < _pages.Count; i++)
            _pages[i].Visible = i == index;
    }

    private void RestoreDarkMonospaceStyles()
    {
        var mono = new Font("Consolas", 9F);
        _details.Font = mono; _details.BackColor = Color.FromArgb(12, 14, 20); _details.BorderStyle = BorderStyle.None;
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

    private void StartStrataMonitor()
    {
        if (_strataTerminal == null) return;
        var strataExe = _options.StrataExecutable;
        if (string.IsNullOrWhiteSpace(strataExe) || !File.Exists(strataExe))
        {
            _strataTerminal.WriteLocalMessage("Strata CLI executable path is not available.\r\n");
            if (_monitorStatus != null) _monitorStatus.Text = "Monitor: CLI not found";
            return;
        }
        var strataDir = string.IsNullOrWhiteSpace(_options.StrataDirectory) ? (Path.GetDirectoryName(strataExe) ?? Environment.CurrentDirectory) : _options.StrataDirectory;
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["STRATA_API_KEY"] = _session.ApiKey, ["STRATA_PROFILE_DIR"] = StrataProfileStore.ResolveDirectory(_options) };
        _strataTerminal.StartProcess(strataExe, ["monitor", "--url", _session.BaseUrl], strataDir, env);
        _strataTerminal.Focus();
    }

    private async Task RefreshStatusAsync()
    {
        if (_checking || IsDisposed) return;
        _checking = true;
        try
        {
            var processExited = false;
            if (_session.InferenceProcess != null) try { _session.InferenceProcess.Refresh(); processExited = _session.InferenceProcess.HasExited; } catch { processExited = true; }
            var healthy = !processExited && await NetworkChecks.IsInferenceHealthyAsync(_session.BaseUrl, _session.ApiKey, requireStatusOk: _session.Engine == InferenceEngine.LlamaCpp);
            _enginePill.PillText = (_session.Engine == InferenceEngine.LlamaCpp ? "llama.cpp: " : "Strata: ") + (processExited ? "EXITED" : healthy ? "healthy" : "not responding");
            _enginePill.DotColor = processExited ? Palette.Danger : healthy ? Palette.Success : Palette.Warning;
            if (_session.SkipSearxng)
            {
                _searxPill.PillText = "SearXNG: skipped";
                _searxPill.DotColor = Palette.Muted;
            }
            else
            {
                var sx = await NetworkChecks.IsSearxngHealthyAsync(_options.SearxngBaseUrl);
                _searxPill.PillText = "SearXNG: " + (sx.Healthy ? "healthy" : "unavailable");
                _searxPill.DotColor = sx.Healthy ? Palette.Success : Palette.Warning;
            }
            _uptimePill.PillText = "Uptime  " + (DateTime.Now - _session.StartedAt).ToString(@"hh\:mm\:ss");
            if (_timer.Interval < 3000) _timer.Interval = 3000;
        }
        catch (Exception ex) { LogService.Error($"Supervisor status check failed: {ex.Message}"); }
        finally { _checking = false; }
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (Tag as string == "exit") return;
        if (e.CloseReason != CloseReason.UserClosing) return;
        var question = _session.InferenceStartedByLauncher
            ? (_session.SkipSearxng
                ? $"Closing this window will stop the {_session.Engine} server started by this launcher. DSH will remain running.\r\n\r\nContinue?"
                : $"Closing this window will stop the {_session.Engine} server started by this launcher. SearXNG and DSH will remain running.\r\n\r\nContinue?")
            : (_session.SkipSearxng
                ? $"Closing this window will leave the existing {_session.Engine} server and DSH running.\r\n\r\nContinue?"
                : $"Closing this window will leave the existing {_session.Engine} server and SearXNG running. DSH will also remain running.\r\n\r\nContinue?");
        if (MessageBox.Show(this, question, "Confirm shutdown", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) e.Cancel = true;
    }

    private void OpenDshUrl() { try { Process.Start(new ProcessStartInfo(_session.DshWebUrl) { UseShellExecute = true }); } catch (Exception ex) { MessageBox.Show(this, ex.Message, "Could not open DSH", MessageBoxButtons.OK, MessageBoxIcon.Error); } }
    private void RestoreFromTray() { ShowInTaskbar = true; Show(); WindowState = FormWindowState.Normal; Activate(); }

    protected override void OnFormClosed(FormClosedEventArgs e) { _trayIcon.Visible = false; _trayIcon.Dispose(); _uptimeTimer.Stop(); _uptimeTimer.Dispose(); _timer.Stop(); _timer.Dispose(); _strataTerminal?.StopProcess(); base.OnFormClosed(e); }
}
