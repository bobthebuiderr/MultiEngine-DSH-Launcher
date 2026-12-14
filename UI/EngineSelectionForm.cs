namespace DSHLauncher;

/// <summary>Engine picker. The cards come from <see cref="EngineRegistry"/>, so a newly registered engine appears automatically.</summary>
internal sealed class EngineSelectionForm : Form
{
    private readonly List<(EngineDescriptor Engine, EngineOptionCard Card)> _cards = [];
    private InferenceEngine _selected;
    public InferenceEngine SelectedEngine => _selected;

    public EngineSelectionForm(LauncherOptions options, InferenceEngine initial = InferenceEngine.LlamaCpp)
    {
        var engines = EngineRegistry.All;
        _selected = engines.Any(e => e.Id == initial) ? initial : engines[0].Id;
        var height = 150 + engines.Count * 88 + 70;
        UiTheme.ConfigureForm(this, "DSH Multi-Engine — Choose engine", new Size(660, height));
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;

        var title = UiTheme.Label("Choose inference engine", title: true);
        title.Location = new Point(28, 22); title.Size = new Size(600, 34); Controls.Add(title);
        var subtitle = UiTheme.Label("Select the local backend that will serve the model to your DSH profile.", muted: true);
        subtitle.Location = new Point(28, 58); subtitle.Size = new Size(600, 24); Controls.Add(subtitle);

        var y = 100;
        foreach (var engine in engines)
        {
            var e = engine;
            var card = new EngineOptionCard { Location = new Point(28, y), Size = new Size(588, 76), TitleText = e.DisplayName, DescriptionText = e.Description, BadgeText = e.Badge, Selected = e.Id == _selected };
            card.Click += (_, _) => Select(e.Id);
            card.DoubleClick += (_, _) => { Select(e.Id); DialogResult = DialogResult.OK; Close(); };
            _cards.Add((e, card)); Controls.Add(card);
            y += 88;
        }

        var tools = UiTheme.Button("Tools..."); tools.Location = new Point(28, y + 12); tools.Size = new Size(110, 38);
        tools.Click += (_, _) => { using var form = new ToolsForm(options); form.ShowDialog(this); };
        var ok = UiTheme.Button("Continue", primary: true); ok.Location = new Point(372, y + 12); ok.Size = new Size(120, 38); ok.DialogResult = DialogResult.OK;
        var cancel = UiTheme.Button("Cancel"); cancel.Location = new Point(504, y + 12); cancel.Size = new Size(112, 38); cancel.DialogResult = DialogResult.Cancel;
        Controls.AddRange([tools, ok, cancel]); AcceptButton = ok; CancelButton = cancel;
        UiTheme.Apply(this);
    }

    private void Select(InferenceEngine id)
    {
        _selected = id;
        foreach (var (engine, card) in _cards) card.Selected = engine.Id == id;
    }
}
