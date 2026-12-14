namespace DSHLauncher;

internal sealed class LaunchSettingsForm : Form
{
    private readonly string _argsPath;
    private readonly string _envPath;
    private readonly SecretStore? _secrets;
    private readonly Action<string, string>? _saveProfile;
    private readonly ModernTabStrip _tabStrip;
    private readonly Panel _tabHost;
    private readonly List<Control> _pages = [];
    private readonly TextBox _args = new() { Multiline = true, ReadOnly = false, AcceptsReturn = true, ScrollBars = ScrollBars.Both, WordWrap = false };
    private readonly TextBox _env = new() { Multiline = true, ReadOnly = false, AcceptsReturn = true, ScrollBars = ScrollBars.Both, WordWrap = false };
    private readonly TextBox _secretsBox = new() { Multiline = true, ReadOnly = false, AcceptsReturn = true, ScrollBars = ScrollBars.Both, WordWrap = false };
    private string _secretsOriginal = "";
    private bool _offeredEnvMigration, _offeredArgMigration;
    private readonly bool _isLlama;
    private readonly LauncherOptions? _options;
    private LlamaQuickSettingsPanel? _quick;

    public string ServerArgumentsText { get; private set; }
    public string DshEnvironmentText { get; private set; }

    /// <param name="secrets">When supplied, a Secrets tab is shown and plaintext keys can be moved into encrypted storage.</param>
    /// <param name="saveProfile">Called with (profile name, argument text) when the user chooses "Save as profile".</param>
    public LaunchSettingsForm(string engineName, string argsText, string envText, string argsPath, string envPath, SecretStore? secrets = null, Action<string, string>? saveProfile = null, bool isLlama = false, LauncherOptions? options = null)
    {
        _options = options;
        _argsPath = argsPath; _envPath = envPath; _secrets = secrets; _saveProfile = saveProfile; _isLlama = isLlama;
        ServerArgumentsText = argsText; DshEnvironmentText = envText;
        UiTheme.ConfigureForm(this, "DSH Multi-Engine — Launch settings", new Size(780, 560), new Size(680, 480));

        var title = UiTheme.Label("Launch settings", title: true);
        title.Location = new Point(24, 18); title.Size = new Size(720, 34); Controls.Add(title);
        var sub = UiTheme.Label("Review or edit the settings directly below, or open the configuration files in Notepad. API keys belong on the Secrets tab (encrypted).", muted: true);
        sub.Location = new Point(24, 54); sub.Size = new Size(720, 24); sub.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right; Controls.Add(sub);

        var tabCard = new RoundedCard
        {
            Location = new Point(24, 90), Size = new Size(716, 366), FillColor = Palette.Surface, BorderColor = Palette.Border, Padding = new Padding(4),
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
        };
        _tabStrip = new ModernTabStrip { Dock = DockStyle.Top };
        _tabHost = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(12, 14, 20), Padding = new Padding(8) };
        _tabStrip.SelectedIndexChanged += (_, _) => ShowPage(_tabStrip.SelectedIndex);

        foreach (var box in new[] { _args, _env, _secretsBox })
        {
            box.Dock = DockStyle.Fill; box.BackColor = Color.FromArgb(12, 14, 20); box.ForeColor = Palette.Text; box.BorderStyle = BorderStyle.None;
            DarkChrome.ApplyDarkScrollbars(box);
        }
        _args.Text = argsText; _env.Text = envText;

        if (_options != null && isLlama)
        {
            _quick = new LlamaQuickSettingsPanel(_options, () => _args.Text, text => _args.Text = text);
            AddPage("Quick settings", _quick);
        }
        else if (_options != null) AddPage("Strata", new StrataInfoPanel(_options));
        AddPage(engineName + " arguments", _args);
        AddPage("DSH environment", _env);
        if (_secrets != null)
        {
            _secretsOriginal = _secrets.ToEditorText();
            _secretsBox.Text = _secretsOriginal;
            AddPage("Secrets (encrypted)", _secretsBox);
        }
        tabCard.Controls.Add(_tabHost);
        tabCard.Controls.Add(_tabStrip);
        Controls.Add(tabCard);
        ShowPage(0);

        var editArgs = UiTheme.Button("Edit in Notepad"); editArgs.Location = new Point(24, 470); editArgs.Size = new Size(134, 38); editArgs.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        var editEnv = UiTheme.Button("Edit DSH env"); editEnv.Location = new Point(168, 470); editEnv.Size = new Size(124, 38); editEnv.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        var saveAs = UiTheme.Button("Save as profile..."); saveAs.Location = new Point(302, 470); saveAs.Size = new Size(142, 38); saveAs.Anchor = AnchorStyles.Bottom | AnchorStyles.Left; saveAs.Visible = _saveProfile != null;
        var back = UiTheme.Button("Back"); back.Location = new Point(454, 470); back.Size = new Size(84, 38); back.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
        var cancel = UiTheme.Button("Cancel"); cancel.Location = new Point(546, 470); cancel.Size = new Size(88, 38); cancel.Anchor = AnchorStyles.Bottom | AnchorStyles.Right; cancel.DialogResult = DialogResult.Cancel;
        var cont = UiTheme.Button("Continue", primary: true); cont.Location = new Point(642, 470); cont.Size = new Size(98, 38); cont.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;

        editArgs.Click += (_, _) => EditArgs();
        editEnv.Click += (_, _) => EditEnv();
        saveAs.Click += (_, _) => SaveAsProfile();
        back.Click += (_, _) => { if (SaveAndValidate()) { DialogResult = DialogResult.Retry; Close(); } };
        cont.Click += (_, _) => { if (SaveAndValidate()) { DialogResult = DialogResult.OK; Close(); } };
        Controls.AddRange([editArgs, editEnv, saveAs, back, cancel, cont]);
        AcceptButton = cont; CancelButton = cancel;

        UiTheme.Apply(this);
        var mono = new Font("Consolas", 9F);
        foreach (var box in new[] { _args, _env, _secretsBox }) { box.Font = mono; box.BackColor = Color.FromArgb(12, 14, 20); box.BorderStyle = BorderStyle.None; }
        Shown += (_, _) => { foreach (var box in new[] { _args, _env, _secretsBox }) { box.SelectionLength = 0; box.SelectionStart = 0; } ActiveControl = cont; };
    }

    private void AddPage(string title, Control page)
    {
        page.Dock = DockStyle.Fill; page.Visible = false;
        _pages.Add(page); _tabHost.Controls.Add(page); _tabStrip.AddTab(title);
    }

    private void ShowPage(int index)
    {
        for (var i = 0; i < _pages.Count; i++) _pages[i].Visible = i == index;
        // The quick tab is a view of the arguments text: refresh it whenever it is shown so it never contradicts the raw editor.
        if (_quick != null && index < _pages.Count && ReferenceEquals(_pages[index], _quick) && !_quick.Dirty) _quick.Reload();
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

    private void SaveAsProfile()
    {
        if (!ValidateOnly()) return;
        var name = PromptForm.Ask(this, "Save launch profile", "Profile name:");
        if (name == null) return;
        try
        {
            _saveProfile!(name, _args.Text);
            MessageBox.Show(this, $"Saved launch profile '{name}'.\r\n\r\nUse it from the previous screen (Back) with the Apply button.", "Profile saved", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Could not save profile", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    private bool ValidateOnly()
    {
        try
        {
            TextParsing.ParseEnvironment(_env.Text);
            if (TextParsing.ParseArguments(_args.Text).Any(x => x.Contains('\0'))) throw new FormatException("Argument contains a null character.");
            return true;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Invalid launch settings", MessageBoxButtons.OK, MessageBoxIcon.Warning); return false; }
    }

    /// <summary>Offers to move literal keys out of the text files into encrypted storage (once per dialog).</summary>
    private void OfferSecretMigration()
    {
        if (_secrets == null) return;
        if (!_offeredEnvMigration)
        {
            var names = SecretStore.FindPlaintextSecrets(_env.Text);
            if (names.Count > 0)
            {
                _offeredEnvMigration = true;
                var answer = MessageBox.Show(this,
                    $"These DSH environment values look like secrets stored in plain text:\r\n\r\n  {string.Join("\r\n  ", names)}\r\n\r\nMove them into encrypted storage (Windows DPAPI, this Windows user only) and replace them with secret: references?",
                    "Protect API keys", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (answer == DialogResult.Yes)
                {
                    _env.Text = _secrets.MovePlaintextSecrets(_env.Text, out _);
                    _secretsOriginal = _secrets.ToEditorText(); _secretsBox.Text = _secretsOriginal;
                }
            }
        }
        if (_isLlama && !_offeredArgMigration && SecretStore.HasPlaintextArgumentKey(_args.Text))
        {
            _offeredArgMigration = true;
            var answer = MessageBox.Show(this,
                "The llama-server arguments contain an API key in plain text (--api-key).\r\n\r\nMove it into encrypted storage as 'LLAMA_API_KEY' and refer to it with secret:LLAMA_API_KEY?",
                "Protect API key", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (answer == DialogResult.Yes)
            {
                _args.Text = _secrets.MovePlaintextArgumentKey(_args.Text, "LLAMA_API_KEY", out _);
                _secretsOriginal = _secrets.ToEditorText(); _secretsBox.Text = _secretsOriginal;
            }
        }
    }

    private bool SaveAndValidate()
    {
        try
        {
            TextParsing.ParseEnvironment(_env.Text);
            if (TextParsing.ParseArguments(_args.Text).Any(x => x.Contains('\0'))) throw new FormatException("Argument contains a null character.");
            if (_quick != null && !_quick.ApplyIfDirty()) return false;
            OfferSecretMigration();
            if (_secrets != null && _secretsBox.Text != _secretsOriginal)
            {
                _secrets.ApplyEditorText(_secretsBox.Text);
                _secretsOriginal = _secrets.ToEditorText(); _secretsBox.Text = _secretsOriginal;
            }
            ConfigStore.Save(_argsPath, _args.Text); ConfigStore.Save(_envPath, _env.Text);
            ServerArgumentsText = _args.Text; DshEnvironmentText = _env.Text;
            return true;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Invalid launch settings", MessageBoxButtons.OK, MessageBoxIcon.Warning); return false; }
    }
}
