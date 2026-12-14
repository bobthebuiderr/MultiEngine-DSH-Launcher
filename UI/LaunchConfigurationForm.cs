using System.Text.RegularExpressions;

namespace DSHLauncher;

internal sealed class LaunchConfigurationForm : Form
{
    private readonly LauncherOptions _options;
    private readonly InferenceEngine _engine;
    private readonly ModelLibrary _library;
    private readonly LaunchProfileStore _profiles;
    private readonly string _lastModel;
    private readonly List<StrataProfileChoice> _strataProfiles;
    private readonly string _lastStrataProfile;
    private readonly List<string> _recentFolders;
    private readonly Dictionary<string, string> _usage;
    private readonly ModernComboBox _modelCombo = new();
    private readonly ModernComboBox _strataProfileCombo = new();
    private readonly ModernComboBox _profileCombo = new();
    private readonly TextBox _filterBox = new();
    private readonly TextBox _folderBox = new();
    private readonly Label _scanStatus;
    private readonly Button _refreshButton;
    private readonly ModernCheckBox _restart = new() { Text = "Restart an existing inference server if needed" };
    private readonly ModernCheckBox _update = new() { Text = "Update DSH to the latest release before launching" };
    private readonly ModernCheckBox _skipSearxng = new() { Text = "Skip SearXNG (run without local search server)" };

    private List<ModelEntry> _allModels = [];
    private CancellationTokenSource? _scanCts;
    private string _warnings = "";

    public LaunchRequest? Request { get; private set; }
    /// <summary>The launch profile the user applied, if any. Its argument text overrides the saved arguments for this launch.</summary>
    public LaunchProfile? LoadedProfile { get; private set; }

    public LaunchConfigurationForm(LauncherOptions options, InferenceEngine engine, ModelLibrary library, LaunchProfileStore profiles,
        string lastModel, List<StrataProfileChoice> strataProfiles, string lastStrataProfile, IEnumerable<string> recentFolders, string? defaultFolder = null,
        bool defaultRestart = false, bool defaultUpdate = false, bool defaultSkipSearxng = false)
    {
        _options = options; _engine = engine; _library = library; _profiles = profiles; _lastModel = lastModel;
        _strataProfiles = strataProfiles; _lastStrataProfile = lastStrataProfile; _recentFolders = recentFolders.ToList();
        _usage = ModelUsageStore.Load(options.Paths.ModelUsageFile);
        var isLlama = engine == InferenceEngine.LlamaCpp;
        UiTheme.ConfigureForm(this, "DSH Multi-Engine — Launcher", isLlama ? new Size(760, 640) : new Size(760, 540), new Size(660, isLlama ? 600 : 500));

        var title = UiTheme.Label(isLlama ? "Launch DSH with llama.cpp" : "Launch DSH with Strata", title: true);
        title.Location = new Point(24, 18); title.Size = new Size(700, 34); Controls.Add(title);
        var sub = UiTheme.Label(isLlama
            ? "Choose a GGUF model and DSH workspace. The launcher supervises llama-server, SearXNG and DSH Web."
            : "Choose a saved Strata serving profile. Its model, context and engine settings remain defined by Strata.", muted: true);
        sub.Location = new Point(24, 55); sub.Size = new Size(700, 32); sub.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right; Controls.Add(sub);

        // ---- saved launch profiles
        var profileLabel = UiTheme.Label("Saved launch profile (optional)"); profileLabel.Location = new Point(24, 92); profileLabel.Size = new Size(400, 20); Controls.Add(profileLabel);
        _profileCombo.Location = new Point(24, 116); _profileCombo.Size = new Size(486, 31); _profileCombo.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right; Controls.Add(_profileCombo);
        var loadProfile = UiTheme.Button("Apply"); loadProfile.Location = new Point(520, 114); loadProfile.Size = new Size(96, 34); loadProfile.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        var deleteProfile = UiTheme.Button("Delete"); deleteProfile.Location = new Point(626, 114); deleteProfile.Size = new Size(98, 34); deleteProfile.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        loadProfile.Click += (_, _) => ApplySelectedProfile(); deleteProfile.Click += (_, _) => DeleteSelectedProfile();
        Controls.AddRange([loadProfile, deleteProfile]);
        RefreshProfileList();

        var y = 164;
        if (isLlama)
        {
            var modelLabel = UiTheme.Label("Model (.gguf)"); modelLabel.Location = new Point(24, y); modelLabel.Size = new Size(200, 20); Controls.Add(modelLabel);
            _filterBox.Location = new Point(24, y + 24); _filterBox.Size = new Size(566, 28); _filterBox.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _filterBox.PlaceholderText = "Filter by name, quantisation, architecture...";
            _filterBox.TextChanged += (_, _) => PopulateModels(null);
            Controls.Add(_filterBox);
            _refreshButton = UiTheme.Button("Rescan"); _refreshButton.Location = new Point(600, y + 21); _refreshButton.Size = new Size(124, 34); _refreshButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _refreshButton.Click += async (_, _) => await ScanAsync();
            Controls.Add(_refreshButton);
            _modelCombo.Location = new Point(24, y + 62); _modelCombo.Size = new Size(700, 31); _modelCombo.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            _modelCombo.SelectedIndexChanged += (_, _) => UpdateModelStatus();
            Controls.Add(_modelCombo);
            _scanStatus = UiTheme.Label("Scanning model folder...", muted: true); _scanStatus.Location = new Point(24, y + 98); _scanStatus.Size = new Size(700, 50); _scanStatus.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(_scanStatus);
            y += 152;
        }
        else
        {
            _refreshButton = new Button(); _scanStatus = new Label();
            var spl = UiTheme.Label("Saved Strata profile"); spl.Location = new Point(24, y); spl.Size = new Size(500, 20); Controls.Add(spl);
            _strataProfileCombo.Location = new Point(24, y + 24); _strataProfileCombo.Size = new Size(700, 31); _strataProfileCombo.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            foreach (var profile in _strataProfiles) _strataProfileCombo.Items.Add(profile);
            var profileIndex = _strataProfiles.FindIndex(p => p.Name.Equals(_lastStrataProfile, StringComparison.OrdinalIgnoreCase));
            if (_strataProfileCombo.Items.Count > 0) _strataProfileCombo.SelectedIndex = profileIndex >= 0 ? profileIndex : 0;
            Controls.Add(_strataProfileCombo);
            var hint = UiTheme.Label("The selected profile supplies the model, context, GPU placement and other Strata settings. The launcher does not rebuild or overwrite it.", muted: true);
            hint.Location = new Point(24, y + 66); hint.Size = new Size(700, 42); hint.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right; Controls.Add(hint);
            y += 114;
        }

        var folderY = y;
        var folderLabel = UiTheme.Label("DSH workspace folder (optional)"); folderLabel.Location = new Point(24, folderY); folderLabel.Size = new Size(400, 20); Controls.Add(folderLabel);
        _folderBox.Location = new Point(24, folderY + 25); _folderBox.Size = new Size(498, 30); _folderBox.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _folderBox.Text = defaultFolder ?? _recentFolders.FirstOrDefault() ?? "";
        Controls.Add(_folderBox);
        var browse = UiTheme.Button("Browse..."); browse.Location = new Point(532, folderY + 23); browse.Size = new Size(92, 34); browse.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        browse.Click += (_, _) => BrowseFolder(); Controls.Add(browse);
        var recentBtn = UiTheme.Button("Recent"); recentBtn.Location = new Point(632, folderY + 23); recentBtn.Size = new Size(92, 34); recentBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        recentBtn.Enabled = _recentFolders.Count > 0;
        recentBtn.Click += (_, _) => ShowRecentFoldersMenu(recentBtn);
        Controls.Add(recentBtn);

        var checkY = folderY + 73;
        _restart.Text = isLlama ? "Restart llama-server even if it is already running" : "Require a fresh Strata start (an existing server will not be terminated)";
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

        FormClosing += (_, _) => { try { _scanCts?.Cancel(); } catch { } };
        if (isLlama) Shown += async (_, _) => await ScanAsync();
    }

    // ================================================================== model discovery

    private async Task ScanAsync()
    {
        if (_engine != InferenceEngine.LlamaCpp) return;
        _scanCts?.Cancel();
        var cts = _scanCts = new CancellationTokenSource();
        var ct = cts.Token;
        _refreshButton.Enabled = false;
        var progress = new Progress<ModelScanProgress>(p =>
        {
            if (IsDisposed || ct.IsCancellationRequested) return;
            _scanStatus.Text = p.Phase == "Reading model headers"
                ? $"Reading model headers... {p.MetadataDone} of {p.MetadataTotal}"
                : $"Scanning folders... {p.DirectoriesScanned} folder(s), {p.FilesFound} model(s) found";
        });
        try
        {
            var selectedBefore = (_modelCombo.SelectedItem as ModelEntry)?.RelativePath ?? _lastModel;
            var result = await _library.DiscoverAsync(_options.ModelDirectory, progress, ct);
            if (ct.IsCancellationRequested || IsDisposed) return;
            _allModels = result.Models.ToList();
            _warnings = string.Join("  ", result.Warnings);
            PopulateModels(selectedBefore);
            await _library.LoadMetadataAsync(_allModels, progress, ct);
            if (ct.IsCancellationRequested || IsDisposed) return;
            PopulateModels((_modelCombo.SelectedItem as ModelEntry)?.RelativePath ?? selectedBefore);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            LogService.For("models").Error("Model scan failed", ex);
            if (!IsDisposed) _scanStatus.Text = "Could not scan the model folder: " + ex.Message;
        }
        finally
        {
            if (!IsDisposed && ReferenceEquals(_scanCts, cts)) _refreshButton.Enabled = true;
        }
    }

    private void PopulateModels(string? preferredRelativePath)
    {
        if (_engine != InferenceEngine.LlamaCpp || IsDisposed) return;
        var keep = preferredRelativePath ?? (_modelCombo.SelectedItem as ModelEntry)?.RelativePath;
        var visible = ModelLibrary.Filter(_allModels, _filterBox.Text);
        _modelCombo.BeginUpdate();
        try
        {
            _modelCombo.Items.Clear();
            foreach (var m in visible) _modelCombo.Items.Add(m);
            if (visible.Count > 0)
            {
                var index = visible.ToList().FindIndex(m => m.RelativePath.Equals(keep, StringComparison.OrdinalIgnoreCase));
                if (index < 0 && !string.IsNullOrWhiteSpace(_options.DefaultModelName))
                    index = visible.ToList().FindIndex(m => Path.GetFileName(m.FullPath).Equals(_options.DefaultModelName, StringComparison.OrdinalIgnoreCase));
                _modelCombo.SelectedIndex = index >= 0 ? index : 0;
            }
        }
        finally { _modelCombo.EndUpdate(); }
        UpdateModelStatus();
    }

    private void UpdateModelStatus()
    {
        if (_engine != InferenceEngine.LlamaCpp || IsDisposed) return;
        var text = new List<string>();
        text.Add(_allModels.Count == 0 ? "No .gguf models found yet." : $"{_modelCombo.Items.Count} of {_allModels.Count} model(s) shown.");
        if (_modelCombo.SelectedItem is ModelEntry m)
        {
            var last = _usage.TryGetValue(m.FullPath, out var engine) ? engine : "";
            text.Add(last.Length > 0 ? $"Last served with: {last}." : "Not served from this launcher before.");
            text.Add("Works with: " + string.Join(", ", m.SupportedEngines) + ".");
        }
        if (_warnings.Length > 0) text.Add(_warnings);
        _scanStatus.Text = string.Join("  ", text);
    }

    // ================================================================== launch profiles

    private void RefreshProfileList()
    {
        _profileCombo.Items.Clear();
        foreach (var p in _profiles.List(_engine)) _profileCombo.Items.Add(p);
        if (_profileCombo.Items.Count > 0) _profileCombo.SelectedIndex = -1;
    }

    private void ApplySelectedProfile()
    {
        if (_profileCombo.SelectedItem is not LaunchProfile p) { MessageBox.Show(this, "Select a saved launch profile first.", "No profile selected", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        LoadedProfile = p;
        if (_engine == InferenceEngine.LlamaCpp)
        {
            _filterBox.Text = "";
            var index = _modelCombo.Items.Cast<ModelEntry>().ToList().FindIndex(m => m.RelativePath.Equals(p.ModelRelativePath, StringComparison.OrdinalIgnoreCase));
            if (index >= 0) _modelCombo.SelectedIndex = index;
            else MessageBox.Show(this, $"The profile's model was not found in the model folder:\r\n{p.ModelRelativePath}", "Model missing", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        else
        {
            var index = _strataProfiles.FindIndex(s => s.Name.Equals(p.StrataProfileName, StringComparison.OrdinalIgnoreCase));
            if (index >= 0) _strataProfileCombo.SelectedIndex = index;
            else MessageBox.Show(this, $"The Strata profile '{p.StrataProfileName}' no longer exists in Strata.", "Strata profile missing", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        if (p.Workspace.Length > 0 && Directory.Exists(p.Workspace)) _folderBox.Text = p.Workspace;
        _skipSearxng.Checked = p.SkipSearxng; _update.Checked = p.UpdateDsh;
    }

    private void DeleteSelectedProfile()
    {
        if (_profileCombo.SelectedItem is not LaunchProfile p) return;
        if (MessageBox.Show(this, $"Delete the launch profile '{p.Name}'?", "Delete profile", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        _profiles.Delete(_engine, p.Name);
        if (ReferenceEquals(LoadedProfile, p)) LoadedProfile = null;
        RefreshProfileList();
    }

    // ================================================================== folders / accept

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

    private static readonly Regex ShardSuffix = new(@"-\d{5}-of-\d{5}$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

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
        if (_engine == InferenceEngine.LlamaCpp && _modelCombo.SelectedItem is not ModelEntry)
        {
            MessageBox.Show(this, _allModels.Count == 0 ? $"No .gguf models were found in:\r\n{_options.ModelDirectory}" : "No model matches the filter.", "No model selected", MessageBoxButtons.OK, MessageBoxIcon.Warning); return;
        }
        var model = _engine == InferenceEngine.LlamaCpp ? (ModelEntry)_modelCombo.SelectedItem! : null;
        if (model is { ShardCount: > 1 } && !Path.GetFileName(model.FullPath).Contains("-00001-of-", StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, "This split model is missing its first part (…-00001-of-…). llama.cpp must be pointed at the first part. Restore the missing file and rescan.", "Incomplete split model", MessageBoxButtons.OK, MessageBoxIcon.Warning); return;
        }
        var modelId = model != null ? Regex.Replace(ShardSuffix.Replace(Path.GetFileNameWithoutExtension(model.FullPath), ""), "[^A-Za-z0-9._-]", "-") : "";
        var strataProfile = _engine == InferenceEngine.Strata ? (StrataProfileChoice)_strataProfileCombo.SelectedItem! : null;
        var workspace = "";
        if (folder.Length > 0)
        {
            var fullPath = Path.GetFullPath(folder);
            var pathRoot = Path.GetPathRoot(fullPath);
            workspace = !string.IsNullOrEmpty(pathRoot) && fullPath.Equals(pathRoot, StringComparison.OrdinalIgnoreCase)
                ? pathRoot
                : fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        Request = new LaunchRequest
        {
            Engine = _engine,
            ModelPath = model?.FullPath ?? "",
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
}
