using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace DSHLauncher;

internal interface ISecretProtector
{
    byte[] Protect(byte[] plain);
    byte[] Unprotect(byte[] protectedData);
}

/// <summary>Windows DPAPI (current-user scope) via crypt32.dll. The blob can only be decrypted by the same Windows user on the same machine.</summary>
internal sealed class DpapiProtector : ISecretProtector
{
    // Extra entropy so another program running as the same user cannot decrypt the file with a bare CryptUnprotectData call.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DSHLauncher.SecretStore.v1");
    private const uint CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    public byte[] Protect(byte[] plain) => Transform(plain, protect: true);
    public byte[] Unprotect(byte[] protectedData) => Transform(protectedData, protect: false);

    private static byte[] Transform(byte[] input, bool protect)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("DPAPI secret storage requires Windows.");
        var inBlob = ToBlob(input);
        var entropyBlob = ToBlob(Entropy);
        var outBlob = new DATA_BLOB();
        try
        {
            var ok = protect
                ? CryptProtectData(ref inBlob, "DSH Launcher secrets", ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob);
            if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error(), protect ? "CryptProtectData failed." : "CryptUnprotectData failed (was the file created by a different Windows user?).");
            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, result.Length);
            return result;
        }
        finally
        {
            if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
            if (entropyBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(entropyBlob.pbData);
            if (outBlob.pbData != IntPtr.Zero) _ = LocalFree(outBlob.pbData);
        }
    }

    private static DATA_BLOB ToBlob(byte[] data)
    {
        var blob = new DATA_BLOB { cbData = data.Length, pbData = Marshal.AllocHGlobal(Math.Max(1, data.Length)) };
        Marshal.Copy(data, 0, blob.pbData, data.Length);
        return blob;
    }

    [StructLayout(LayoutKind.Sequential)] private struct DATA_BLOB { public int cbData; public IntPtr pbData; }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DATA_BLOB dataIn, string description, ref DATA_BLOB entropy, IntPtr reserved, IntPtr prompt, uint flags, out DATA_BLOB dataOut);

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DATA_BLOB dataIn, IntPtr description, ref DATA_BLOB entropy, IntPtr reserved, IntPtr prompt, uint flags, out DATA_BLOB dataOut);

    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr handle);
}

/// <summary>
/// Encrypted storage for authentication secrets (API keys). Ordinary configuration, DSH environment variables and secrets are
/// kept apart: configuration stays in launcher-config.json, environment variables in dsh-env.txt, and secrets here in secrets.dat.
/// Settings refer to a secret as <c>secret:NAME</c>, so no plaintext key has to be written to a text file.
/// </summary>
internal sealed class SecretStore
{
    public const string ReferencePrefix = "secret:";
    private const string Header = "DSHS1\n";
    private static readonly Logger Log = LogService.For("security");

    private readonly string _path;
    private readonly ISecretProtector _protector;
    private readonly SortedDictionary<string, string> _secrets = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public SecretStore(string path, ISecretProtector protector)
    {
        _path = path;
        _protector = protector;
        Load();
    }

    public static SecretStore Open(LauncherPaths paths) => new(paths.SecretsFile, new DpapiProtector());

    public IReadOnlyList<string> Names { get { lock (_gate) return _secrets.Keys.ToList(); } }

    public bool TryGet(string name, out string value)
    {
        lock (_gate) return _secrets.TryGetValue(name, out value!);
    }

    public void Set(string name, string value)
    {
        ValidateName(name);
        lock (_gate) _secrets[name] = value;
        SecretRedactor.Register(value);
    }

    public bool Remove(string name) { lock (_gate) return _secrets.Remove(name); }

    public static bool IsReference(string? value) =>
        value != null && value.StartsWith(ReferencePrefix, StringComparison.OrdinalIgnoreCase) && value.Length > ReferencePrefix.Length;

    /// <summary>Resolves <c>secret:NAME</c> to its value; any other text is returned unchanged. Throws if the reference is unknown.</summary>
    public string Resolve(string value)
    {
        if (!IsReference(value)) return value;
        var name = value[ReferencePrefix.Length..].Trim();
        if (TryGet(name, out var secret)) return secret;
        throw new InvalidOperationException($"The setting refers to secret '{name}', which is not stored. Add it on the Secrets tab of the launch settings.");
    }

    /// <summary>Resolves every <c>secret:NAME</c> value in an environment map and registers all values for log redaction.</summary>
    public Dictionary<string, string> ResolveEnvironment(IDictionary<string, string> environment)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in environment)
        {
            var resolved = Resolve(value);
            result[key] = resolved;
            if (IsReference(value) || SecretRedactor.IsSensitiveName(key)) SecretRedactor.Register(resolved);
        }
        return result;
    }

    /// <summary>Resolves <c>secret:NAME</c> tokens in a parsed argument list (for example <c>--api-key secret:LLAMA</c>).</summary>
    public List<string> ResolveArguments(IEnumerable<string> tokens)
    {
        var result = new List<string>();
        foreach (var token in tokens)
        {
            var eq = token.IndexOf('=');
            if (eq > 0 && IsReference(token[(eq + 1)..]))
            {
                var value = Resolve(token[(eq + 1)..]);
                SecretRedactor.Register(value);
                result.Add(token[..(eq + 1)] + value);
            }
            else
            {
                var value = Resolve(token);
                if (!ReferenceEquals(value, token) && value != token) SecretRedactor.Register(value);
                result.Add(value);
            }
        }
        return result;
    }

    public void RegisterAllForRedaction()
    {
        lock (_gate) SecretRedactor.RegisterMany(_secrets.Values);
    }

    public void Save()
    {
        byte[] blob;
        lock (_gate)
        {
            var json = JsonSerializer.Serialize(new Dictionary<string, string>(_secrets));
            blob = Encoding.ASCII.GetBytes(Header).Concat(_protector.Protect(Encoding.UTF8.GetBytes(json))).ToArray();
        }
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        File.WriteAllBytes(temp, blob);
        if (File.Exists(_path)) File.Replace(temp, _path, null); else File.Move(temp, _path);
        Log.Info($"Encrypted secrets saved ({Names.Count} entries).");
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var bytes = File.ReadAllBytes(_path);
            var header = Encoding.ASCII.GetBytes(Header);
            if (bytes.Length <= header.Length || !bytes.Take(header.Length).SequenceEqual(header))
                throw new InvalidDataException("Unrecognised secrets file format.");
            var json = Encoding.UTF8.GetString(_protector.Unprotect(bytes[header.Length..]));
            var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [];
            lock (_gate) foreach (var (k, v) in loaded) _secrets[k] = v;
            RegisterAllForRedaction();
        }
        catch (Exception ex)
        {
            Log.Error($"Could not read the encrypted secrets file {_path}; secrets will be unavailable until it is repaired or re-entered.", ex);
        }
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.'))
            throw new FormatException($"'{name}' is not a valid secret name. Use letters, digits, '_', '-' and '.'.");
    }

    // ---------------------------------------------------------------- UI text round trip

    public const string Placeholder = "********";

    /// <summary>The editable text shown on the Secrets tab. Values are masked so shoulder-surfing or screenshots do not leak them.</summary>
    public string ToEditorText()
    {
        var builder = new StringBuilder();
        builder.AppendLine("# Encrypted secrets (Windows DPAPI, this Windows user only). One NAME=value per line.");
        builder.AppendLine("# Existing values are shown masked; leave a masked line unchanged to keep its value.");
        builder.AppendLine("# Refer to a secret elsewhere as secret:NAME, e.g. STRATA_API_KEY=secret:STRATA_API_KEY in dsh-env.txt");
        builder.AppendLine("# or --api-key / secret:LLAMA_KEY in the llama-server arguments.");
        foreach (var name in Names) builder.AppendLine($"{name}={Placeholder}");
        return builder.ToString();
    }

    /// <summary>Applies text from the Secrets tab. Masked lines keep their value; removed lines delete the secret.</summary>
    public void ApplyEditorText(string text)
    {
        var incoming = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lineNumber = 0;
        foreach (var raw in text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
        {
            lineNumber++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var split = line.IndexOf('=');
            if (split < 1) throw new FormatException($"Secrets, line {lineNumber}: expected NAME=value.");
            var name = line[..split].Trim();
            ValidateName(name);
            incoming[name] = line[(split + 1)..].Trim();
        }
        lock (_gate)
        {
            foreach (var existing in _secrets.Keys.ToList())
                if (!incoming.ContainsKey(existing)) _secrets.Remove(existing);
            foreach (var (name, value) in incoming)
            {
                if (value == Placeholder && _secrets.ContainsKey(name)) continue;
                if (value == Placeholder) throw new FormatException($"Secret '{name}' has no stored value; enter the real value instead of {Placeholder}.");
                _secrets[name] = value;
                SecretRedactor.Register(value);
            }
        }
        Save();
    }

    /// <summary>
    /// Finds secret-looking literals in dsh-env.txt text and returns the names, so the UI can offer to move them
    /// into encrypted storage. Existing <c>secret:</c> references are not flagged.
    /// </summary>
    public static List<string> FindPlaintextSecrets(string environmentText)
    {
        var found = new List<string>();
        foreach (var raw in environmentText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var split = line.IndexOf('=');
            if (split < 1) continue;
            var key = line[..split].Trim();
            var value = line[(split + 1)..].Trim().Trim('"', '\'');
            if (SecretRedactor.IsSensitiveName(key) && value.Length > 0 && !IsReference(value)) found.Add(key);
        }
        return found;
    }

    /// <summary>Finds a literal value after --api-key (separate-line, space or = forms) in arguments text.</summary>
    public static bool HasPlaintextArgumentKey(string argumentsText) => MoveArgumentKey(argumentsText, null, out _) != argumentsText || FindLiteralKey(argumentsText) != null;

    private static string? FindLiteralKey(string text)
    {
        var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.StartsWith("--api-key=", StringComparison.OrdinalIgnoreCase)) { var v = line[10..].Trim(); if (v.Length > 0 && !IsReference(v)) return v; }
            else if (line.Equals("--api-key", StringComparison.OrdinalIgnoreCase))
            {
                for (var j = i + 1; j < lines.Length; j++)
                {
                    var next = lines[j].Trim();
                    if (next.Length == 0 || next.StartsWith('#')) continue;
                    if (!IsReference(next) && !next.StartsWith('-')) return next;
                    break;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Replaces a literal --api-key value in llama-server arguments with a secret: reference and stores the value.
    /// Returns the rewritten text; <paramref name="movedName"/> is the secret name used, or null if nothing was literal.
    /// </summary>
    public string MovePlaintextArgumentKey(string argumentsText, string secretName, out string? movedName)
    {
        var literal = FindLiteralKey(argumentsText);
        if (literal == null) { movedName = null; return argumentsText; }
        Set(secretName, literal);
        Save();
        movedName = secretName;
        return MoveArgumentKey(argumentsText, ReferencePrefix + secretName, out _);
    }

    private static string MoveArgumentKey(string text, string? replacement, out bool changed)
    {
        changed = false;
        if (replacement == null) return text;
        var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.StartsWith("--api-key=", StringComparison.OrdinalIgnoreCase) && !IsReference(line[10..].Trim())) { lines[i] = "--api-key=" + replacement; changed = true; }
            else if (line.Equals("--api-key", StringComparison.OrdinalIgnoreCase))
            {
                for (var j = i + 1; j < lines.Length; j++)
                {
                    var next = lines[j].Trim();
                    if (next.Length == 0 || next.StartsWith('#')) continue;
                    if (!IsReference(next) && !next.StartsWith('-')) { lines[j] = replacement; changed = true; }
                    break;
                }
            }
        }
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>Moves plaintext secret values out of environment text into the store, replacing them with secret: references.</summary>
    public string MovePlaintextSecrets(string environmentText, out List<string> moved)
    {
        moved = [];
        var lines = environmentText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var split = line.IndexOf('=');
            if (split < 1) continue;
            var key = line[..split].Trim();
            var value = line[(split + 1)..].Trim().Trim('"', '\'');
            if (!SecretRedactor.IsSensitiveName(key) || value.Length == 0 || IsReference(value)) continue;
            Set(key, value);
            lines[i] = $"{key}={ReferencePrefix}{key}";
            moved.Add(key);
        }
        if (moved.Count > 0) Save();
        return string.Join(Environment.NewLine, lines);
    }
}
