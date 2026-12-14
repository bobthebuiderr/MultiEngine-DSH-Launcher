namespace DSHLauncher;

/// <summary>A small modal "enter one line of text" dialog in the launcher's theme.</summary>
internal sealed class PromptForm : Form
{
    private readonly TextBox _input = new();
    public string Value => _input.Text.Trim();

    private PromptForm(string title, string label, string initial)
    {
        UiTheme.ConfigureForm(this, title, new Size(460, 170));
        FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
        var l = UiTheme.Label(label); l.Location = new Point(20, 18); l.Size = new Size(420, 22); Controls.Add(l);
        _input.Location = new Point(20, 46); _input.Size = new Size(420, 28); _input.Text = initial; _input.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        Controls.Add(_input);
        var ok = UiTheme.Button("Save", primary: true); ok.Location = new Point(236, 104); ok.Size = new Size(100, 36); ok.DialogResult = DialogResult.OK;
        var cancel = UiTheme.Button("Cancel"); cancel.Location = new Point(344, 104); cancel.Size = new Size(96, 36); cancel.DialogResult = DialogResult.Cancel;
        Controls.AddRange([ok, cancel]); AcceptButton = ok; CancelButton = cancel;
        UiTheme.Apply(this);
        Shown += (_, _) => { _input.SelectAll(); _input.Focus(); };
    }

    /// <summary>Returns the trimmed text, or null if cancelled or empty.</summary>
    public static string? Ask(IWin32Window? owner, string title, string label, string initial = "")
    {
        using var form = new PromptForm(title, label, initial);
        return form.ShowDialog(owner) == DialogResult.OK && form.Value.Length > 0 ? form.Value : null;
    }
}
