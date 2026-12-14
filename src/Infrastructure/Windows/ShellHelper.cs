using System.ComponentModel;
using System.Diagnostics;

namespace DSHLauncher;

/// <summary>Result of an attempt to show something to the user in Windows Explorer / the default browser.</summary>
internal readonly record struct ShellResult(bool Success, string Message)
{
    public static ShellResult Ok(string message = "") => new(true, message);
    public static ShellResult Fail(string message) => new(false, message);
}

internal static class ShellHelper
{
    private static readonly Logger Log = LogService.For("shell");

    /// <summary>The real location of explorer.exe. It lives in %SystemRoot%, NOT in System32.</summary>
    public static string ExplorerPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

    /// <summary>
    /// Opens <paramref name="folder"/> in Explorer. The path is normalised, verified to exist (optionally created),
    /// and passed through ArgumentList so spaces and special characters cannot break the command line.
    /// On failure the message contains the full resolved path so the user can see exactly what was attempted.
    /// </summary>
    public static ShellResult OpenFolder(string? folder, bool createIfMissing = false)
    {
        if (string.IsNullOrWhiteSpace(folder)) return ShellResult.Fail("No folder path is configured.");

        string resolved;
        try { resolved = LauncherPaths.TrimSeparators(Path.GetFullPath(Environment.ExpandEnvironmentVariables(folder.Trim()))); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return ShellResult.Fail($"The folder path is not valid:\r\n{folder}\r\n\r\n{ex.Message}");
        }

        if (File.Exists(resolved)) return ShellResult.Fail($"The path is a file, not a folder:\r\n{resolved}");
        if (!Directory.Exists(resolved))
        {
            if (!createIfMissing) return ShellResult.Fail($"The folder does not exist:\r\n{resolved}");
            try { Directory.CreateDirectory(resolved); }
            catch (Exception ex) { return ShellResult.Fail($"The folder does not exist and could not be created:\r\n{resolved}\r\n\r\n{ex.Message}"); }
        }

        try
        {
            var explorer = ExplorerPath;
            ProcessStartInfo info;
            if (File.Exists(explorer))
            {
                info = new ProcessStartInfo(explorer) { UseShellExecute = false };
                info.ArgumentList.Add(resolved);
            }
            else
            {
                // Explorer was not where Windows normally keeps it; let the shell choose the folder handler.
                info = new ProcessStartInfo(resolved) { UseShellExecute = true };
            }
            using var process = Process.Start(info);
            Log.Info($"Opened folder: {resolved}");
            return ShellResult.Ok(resolved);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            Log.Error($"Could not open folder {resolved}", ex);
            return ShellResult.Fail($"Could not open the folder:\r\n{resolved}\r\n\r\n{ex.Message}");
        }
    }

    /// <summary>Opens one of the launcher's own text/JSON files in the user's default editor. Other file types are refused.</summary>
    public static ShellResult OpenFile(string? file)
    {
        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file)) return ShellResult.Fail($"The file does not exist:\r\n{file}");
        var full = Path.GetFullPath(file);
        if (!new[] { ".json", ".txt", ".log" }.Contains(Path.GetExtension(full), StringComparer.OrdinalIgnoreCase))
            return ShellResult.Fail($"Only .json, .txt and .log files can be opened from here:\r\n{full}");
        try { using var process = Process.Start(new ProcessStartInfo(full) { UseShellExecute = true }); return ShellResult.Ok(full); }
        catch (Exception ex) { return ShellResult.Fail($"Could not open the file:\r\n{full}\r\n\r\n{ex.Message}"); }
    }

    /// <summary>Opens an http(s) URL in the default browser. Other schemes are refused.</summary>
    public static ShellResult OpenUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return ShellResult.Fail($"Not a valid web address: {url}");
        try
        {
            using var process = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            return ShellResult.Ok(uri.AbsoluteUri);
        }
        catch (Exception ex) { return ShellResult.Fail($"Could not open {uri.AbsoluteUri}:\r\n{ex.Message}"); }
    }
}
