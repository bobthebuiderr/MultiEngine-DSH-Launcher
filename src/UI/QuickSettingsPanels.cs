namespace DSHLauncher;

/// <summary>
/// A form view of the common llama-server settings. It reads from and writes to the same argument text as the raw editor
/// (through <see cref="LlamaArgumentEditor"/>), so advanced users keep full text control and everyone else gets labelled fields.
/// Host/port live in launcher-config.json and are edited here with the network-exposure rules enforced.
/// </summary>
internal sealed class LlamaQuickSettingsPanel : Panel
{
    private readonly LauncherOptions _options;
    private readonly Func<string> _getArguments;
    private readonly Action<string> _setArguments;
    private readonly Dictionary<LlamaSetting, Control> _inputs = new();
    private readonly TextBox _host = new(), _port = new();
    private readonly ModernCheckBox _allowNetwork = new() { Text = "Allow other computers to use this server (requires an API key)" };
    private readonly Label _status;
    private bool _dirty, _loading;

    public bool Dirty => _dirty;

    public LlamaQuickSettingsPanel(LauncherOptions options, Func<string> getArguments, Action<string> setArguments)
    {
        _options = options; _getArguments = getArguments; _setArguments = setArguments;
        Dock = DockStyle.Fill; AutoScroll = true; BackColor = Color.FromArgb(12, 14, 20);

        var y = 12;
        void Row(string label, Control input, string hint, int width = 180)
        {
            var l = UiTheme.Label(label); l.Location = new Point(14, y + 4); l.Size = new Size(190, 22); l.BackColor = BackColor; Controls.Add(l);
            input.Location = new Point(210, y); input.Size = new Size(width, 28); Controls.Add(input);
            var h = UiTheme.Label(hint, muted: true); h.Location = new Point(210 + width + 12, y + 4); h.Size = new Size(380, 22); h.BackColor = BackColor; Controls.Add(h);
            y += 38;
        }
        TextBox Text(LlamaSetting s) { var t = new TextBox(); t.TextChanged += (_, _) => { if (!_loading) _dirty = true; }; _inputs[s] = t; return t; }
        ModernComboBox Combo(LlamaSetting s, params string[] items)
        {
            var c = new ModernComboBox(); c.Items.AddRange(items); c.SelectedIndexChanged += (_, _) => { if (!_loading) _dirty = true; }; _inputs[s] = c; return c;
        }

        Row("Context size (-c)", Text(LlamaSetting.Context), "Tokens of context, e.g. 65536");
        Row("GPU layers (-ngl)", Text(LlamaSetting.GpuLayers), "99 or all = everything on the GPU");
        Row("Devices (--device)", Text(LlamaSetting.Device), "e.g. ROCm0 or ROCm0,ROCm1 (llama-server --list-devices)");
        Row("Tensor split (--tensor-split)", Text(LlamaSetting.TensorSplit), "Share per GPU, e.g. 1,1");
        Row("Flash attention", Combo(LlamaSetting.FlashAttention, "(unset)", "on", "off", "auto"), "Usually on; required for quantised V cache");
        Row("KV cache K type", Text(LlamaSetting.CacheTypeK), "f16, q8_0, q4_0 ...");
        Row("KV cache V type", Text(LlamaSetting.CacheTypeV), "f16, q8_0, q4_0 ...");
        Row("Parallel sequences", Text(LlamaSetting.Parallel), "Simultaneous requests (each needs its own context share)");

        _host.TextChanged += (_, _) => { if (!_loading) _dirty = true; }; _port.TextChanged += (_, _) => { if (!_loading) _dirty = true; };
        _allowNetwork.CheckedChanged += (_, _) => { if (!_loading) _dirty = true; };
        Row("Listen address", _host, "127.0.0.1 keeps the server private to this PC");
        Row("Port", _port, "Default 8080", width: 100);
        _allowNetwork.Location = new Point(14, y); _allowNetwork.Size = new Size(560, 26); _allowNetwork.BackColor = BackColor; Controls.Add(_allowNetwork);
        y += 36;

        var reload = UiTheme.Button("Reload from arguments"); reload.Location = new Point(14, y); reload.Size = new Size(180, 34);
        var apply = UiTheme.Button("Apply to arguments", primary: true); apply.Location = new Point(204, y); apply.Size = new Size(170, 34);
        reload.Click += (_, _) => Reload(); apply.Click += (_, _) => TryApply(showErrors: true);
        Controls.AddRange([reload, apply]);
        _status = UiTheme.Label("Changes here are written into the arguments text. Anything not shown stays untouched.", muted: true);
        _status.Location = new Point(384, y + 6); _status.Size = new Size(430, 22); _status.BackColor = BackColor; Controls.Add(_status);

        Reload();
    }

    /// <summary>Re-reads the fields from the current argument text and launcher options.</summary>
    public void Reload()
    {
        _loading = true;
        try
        {
            var values = LlamaArgumentEditor.Read(_getArguments());
            foreach (var (setting, control) in _inputs)
            {
                values.TryGetValue(setting, out var value);
                if (control is ModernComboBox combo) combo.SelectedItem = string.IsNullOrEmpty(value) ? "(unset)" : value;
                else control.Text = value ?? "";
            }
            _host.Text = _options.LlamaHostAddress; _port.Text = _options.LlamaPort.ToString(); _allowNetwork.Checked = _options.AllowNetworkExposure;
            _dirty = false;
        }
        finally { _loading = false; }
    }

    /// <summary>Applies pending edits (used before Continue). Returns false and shows the reason if a value is invalid.</summary>
    public bool ApplyIfDirty() => !_dirty || TryApply(showErrors: true);

    private bool TryApply(bool showErrors)
    {
        try
        {
            var values = new Dictionary<LlamaSetting, string?>();
            foreach (var (setting, control) in _inputs)
            {
                var text = control is ModernComboBox combo ? (combo.SelectedItem as string ?? "") : control.Text;
                values[setting] = text == "(unset)" ? "" : text.Trim();
            }
            ApplyNetwork();
            _setArguments(LlamaArgumentEditor.Apply(_getArguments(), values));
            _dirty = false;
            _status.Text = "Applied.";
            return true;
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException)
        {
            _status.Text = ex.Message;
            if (showErrors) MessageBox.Show(this, ex.Message, "Quick settings", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
    }

    private void ApplyNetwork()
    {
        if (!int.TryParse(_port.Text.Trim(), out var port) || port is < 1 or > 65535) throw new FormatException("The port must be a number between 1 and 65535.");
        var host = _host.Text.Trim();
        var changed = host != _options.LlamaHostAddress || port != _options.LlamaPort || _allowNetwork.Checked != _options.AllowNetworkExposure;
        if (!changed) return;

        var previous = (_options.LlamaHostAddress, _options.LlamaPort, _options.AllowNetworkExposure);
        _options.LlamaHostAddress = host; _options.LlamaPort = port; _options.AllowNetworkExposure = _allowNetwork.Checked;
        try
        {
            OptionsValidator.Validate(_options);          // throws InvalidDataException with the exact reason (e.g. exposure not allowed)
            AppPaths.SaveOptions(_options);
        }
        catch
        {
            (_options.LlamaHostAddress, _options.LlamaPort, _options.AllowNetworkExposure) = previous;
            throw;
        }
    }
}

/// <summary>Read-only overview of the Strata CLI, profile folder and discovered profiles, with a refresh button.</summary>
internal sealed class StrataInfoPanel : Panel
{
    private readonly LauncherOptions _options;
    private readonly TextBox _text = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill, BorderStyle = BorderStyle.None };

    public StrataInfoPanel(LauncherOptions options)
    {
        _options = options;
        Dock = DockStyle.Fill; BackColor = Color.FromArgb(12, 14, 20);
        var bar = new Panel { Dock = DockStyle.Top, Height = 44, BackColor = Palette.Surface };
        var refresh = UiTheme.Button("Refresh profiles"); refresh.Location = new Point(8, 6); refresh.Size = new Size(150, 32);
        var note = UiTheme.Label("Strata profiles stay native to Strata; the launcher only selects them.", muted: true); note.Location = new Point(172, 11); note.Size = new Size(520, 22); note.BackColor = Palette.Surface;
        bar.Controls.AddRange([refresh, note]);
        _text.BackColor = Color.FromArgb(12, 14, 20); _text.ForeColor = Palette.Text; _text.Font = new Font("Consolas", 9F);
        Controls.Add(_text); Controls.Add(bar);
        refresh.Click += async (_, _) => await RefreshAsync();
        Shown();
    }

    private async void Shown() => await RefreshAsync();

    private async Task RefreshAsync()
    {
        _text.Text = "Checking Strata...";
        var lines = new List<string>();
        try
        {
            string cli;
            try { cli = StrataProfileStore.ResolveCliExecutable(_options); } catch (Exception ex) { cli = "(not found: " + ex.Message.Split('\n')[0].Trim() + ")"; }
            lines.Add($"CLI executable   : {cli}");
            lines.Add($"Profile folder   : {StrataProfileStore.ResolveDirectory(_options)}");
            lines.Add($"Fallback endpoint: {_options.StrataBaseUrl}  (the profile's own host/port is used when it defines one)");
            var profiles = await Task.Run(() => StrataProfileStore.Discover(_options));
            lines.Add($"Saved profiles   : {profiles.Count}");
            foreach (var p in profiles) lines.Add("   - " + p.Name);
            var healthy = await NetworkChecks.IsInferenceHealthyAsync(_options.StrataBaseUrl, null);
            lines.Add($"Runtime status   : {(healthy ? "a Strata API is answering at the fallback endpoint" : "nothing is answering at the fallback endpoint")}");
        }
        catch (Exception ex) { lines.Add("Could not query Strata: " + SecretRedactor.Redact(ex.Message)); }
        if (!IsDisposed) _text.Text = string.Join(Environment.NewLine, lines);
    }
}
