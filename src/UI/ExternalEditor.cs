using System.Diagnostics;
using System.Text;

namespace DSHLauncher;

internal static class ExternalEditor
{
    public static string? EditInNotepad(string initialText, string title)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dsh-launcher-edit-{Guid.NewGuid():N}.txt");
        Process? notepad = null;
        try
        {
            File.WriteAllText(path, initialText, new UTF8Encoding(false));
            var notepadPath = Path.Combine(Environment.SystemDirectory, "notepad.exe");
            var psi = new ProcessStartInfo(notepadPath) { UseShellExecute = false, CreateNoWindow = false };
            psi.ArgumentList.Add(path);
            notepad = Process.Start(psi);
            if (notepad == null) return null;

            using var prompt = new Form();
            UiTheme.ConfigureForm(prompt, "DSH Multi-Engine — " + title, new Size(560, 220));
            prompt.FormBorderStyle = FormBorderStyle.FixedDialog;
            prompt.MaximizeBox = false;
            prompt.MinimizeBox = false;
            var heading = UiTheme.Label(title, title: true);
            heading.Location = new Point(24, 20); heading.Size = new Size(500, 32);
            var body = UiTheme.Label("Edit the settings in Notepad and save the file (Ctrl+S). Then click Done to return to the launcher.", muted: true);
            body.Location = new Point(24, 62); body.Size = new Size(500, 54);
            var hint = UiTheme.Label("Changes are read from the temporary file after you click Done.", muted: true);
            hint.Location = new Point(24, 118); hint.Size = new Size(500, 24);
            var cancel = UiTheme.Button("Cancel launch"); cancel.Location = new Point(322, 164); cancel.DialogResult = DialogResult.Cancel;
            var done = UiTheme.Button("Done", primary: true); done.Location = new Point(434, 164); done.DialogResult = DialogResult.OK;
            prompt.Controls.AddRange([heading, body, hint, cancel, done]);
            prompt.AcceptButton = done; prompt.CancelButton = cancel;
            UiTheme.Apply(prompt);
            if (prompt.ShowDialog() != DialogResult.OK) return null;

            // Notepad can remain open after the user presses Done. Ask it to close,
            // but do not force-kill an unrelated Notepad instance if Windows delegated the file.
            try
            {
                notepad.Refresh();
                if (!notepad.HasExited) notepad.CloseMainWindow();
            }
            catch { }
            return File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Could not open or read Notepad settings: {ex.Message}", title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return null;
        }
        finally
        {
            try
            {
                if (notepad != null)
                {
                    notepad.Refresh();
                    if (!notepad.HasExited) notepad.CloseMainWindow();
                }
            }
            catch { }
            notepad?.Dispose();
            try { File.Delete(path); } catch { }
        }
    }
}
