using System.Text;
using System.Text.RegularExpressions;

namespace DSHLauncher;

/// <summary>Facts about a model read from its GGUF header (never the weights).</summary>
internal sealed record GgufMetadata(
    string Architecture, string Name, string Quantization, long? ContextLength, string SizeLabel, int? BlockCount, uint Version, string Error)
{
    public static GgufMetadata Unreadable(string error) => new("", "", "", null, "", null, 0, error);
    public bool IsValid => Error.Length == 0;
}

/// <summary>
/// Reads the key/value metadata block at the start of a GGUF file. Only the keys the launcher displays are kept; everything else
/// (including huge tokenizer arrays) is skipped by seeking. All sizes read from the file are bounds-checked so a corrupt or hostile
/// file cannot cause large allocations or long loops.
/// </summary>
internal static class GgufReader
{
    private const long MaxMetadataBytes = 64L * 1024 * 1024;
    private const int MaxStringBytes = 4 * 1024 * 1024;
    private const ulong MaxKeyValueCount = 200_000;

    // llama.cpp's llama_ftype enumeration.
    private static readonly Dictionary<uint, string> FileTypes = new()
    {
        [0] = "F32", [1] = "F16", [2] = "Q4_0", [3] = "Q4_1", [7] = "Q8_0", [8] = "Q5_0", [9] = "Q5_1", [10] = "Q2_K",
        [11] = "Q3_K_S", [12] = "Q3_K_M", [13] = "Q3_K_L", [14] = "Q4_K_S", [15] = "Q4_K_M", [16] = "Q5_K_S", [17] = "Q5_K_M",
        [18] = "Q6_K", [19] = "IQ2_XXS", [20] = "IQ2_XS", [21] = "Q2_K_S", [22] = "IQ3_XS", [23] = "IQ3_XXS", [24] = "IQ1_S",
        [25] = "IQ4_NL", [26] = "IQ3_S", [27] = "IQ3_M", [28] = "IQ2_S", [29] = "IQ2_M", [30] = "IQ4_XS", [31] = "IQ1_M",
        [32] = "BF16", [36] = "TQ1_0", [37] = "TQ2_0", [38] = "MXFP4"
    };

    private static readonly Regex QuantInName = new(@"(?i)(?<![A-Za-z0-9])(UD-)?(IQ\d_[A-Z0-9]+|Q\d_K(?:_[A-Z]+)?|Q\d_\d|MXFP4|BF16|F16|F32)(?![A-Za-z0-9])", RegexOptions.Compiled);

    public static GgufMetadata Read(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
            return Read(stream, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return GgufMetadata.Unreadable(ex.Message);
        }
    }

    internal static GgufMetadata Read(Stream stream, string pathForFallback)
    {
        try
        {
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            if (stream.Length < 24 || reader.ReadUInt32() != 0x46554747u)      // "GGUF" little-endian
                return GgufMetadata.Unreadable("not a GGUF file");
            var version = reader.ReadUInt32();
            if (version is < 1 or > 3) return GgufMetadata.Unreadable($"unsupported GGUF version {version}");
            _ = version == 1 ? reader.ReadUInt32() : reader.ReadUInt64();      // tensor count
            var kvCount = version == 1 ? reader.ReadUInt32() : reader.ReadUInt64();
            if (kvCount > MaxKeyValueCount) return GgufMetadata.Unreadable("implausible metadata size");

            string architecture = "", name = "", sizeLabel = "";
            uint? fileType = null;
            var contextLengths = new Dictionary<string, long>();
            var blockCounts = new Dictionary<string, int>();

            for (ulong i = 0; i < kvCount; i++)
            {
                if (stream.Position > MaxMetadataBytes) break;
                var key = ReadString(reader, version);
                if (key.StartsWith("tokenizer.", StringComparison.Ordinal)) break;       // always written after the keys we need
                var type = reader.ReadUInt32();

                if (key == "general.architecture" && type == 8) architecture = ReadString(reader, version);
                else if (key == "general.name" && type == 8) name = ReadString(reader, version);
                else if (key == "general.size_label" && type == 8) sizeLabel = ReadString(reader, version);
                else if (key == "general.file_type" && TryReadInteger(reader, type, out var ft)) fileType = (uint)ft;
                else if (key.EndsWith(".context_length", StringComparison.Ordinal) && TryReadInteger(reader, type, out var ctx)) contextLengths[key] = ctx;
                else if (key.EndsWith(".block_count", StringComparison.Ordinal) && TryReadInteger(reader, type, out var blocks)) blockCounts[key] = (int)Math.Min(blocks, int.MaxValue);
                else SkipValue(reader, type, version);
            }

            long? context = contextLengths.TryGetValue(architecture + ".context_length", out var c) ? c : contextLengths.Values.Cast<long?>().FirstOrDefault();
            int? block = blockCounts.TryGetValue(architecture + ".block_count", out var b) ? b : blockCounts.Values.Cast<int?>().FirstOrDefault();
            var quant = fileType.HasValue && FileTypes.TryGetValue(fileType.Value, out var q) ? q : GuessQuantFromName(pathForFallback);
            return new GgufMetadata(architecture, name, quant, context, sizeLabel, block, version, "");
        }
        catch (EndOfStreamException) { return GgufMetadata.Unreadable("truncated GGUF header"); }
        catch (InvalidDataException ex) { return GgufMetadata.Unreadable(ex.Message); }
    }

    public static string GuessQuantFromName(string path)
    {
        var match = QuantInName.Match(Path.GetFileNameWithoutExtension(path));
        return match.Success ? match.Value.ToUpperInvariant() : "";
    }

    private static string ReadString(BinaryReader reader, uint version)
    {
        var length = version == 1 ? reader.ReadUInt32() : reader.ReadUInt64();
        if (length > MaxStringBytes) throw new InvalidDataException("implausible string length in GGUF metadata");
        var bytes = reader.ReadBytes((int)length);
        if (bytes.Length != (int)length) throw new EndOfStreamException();
        return Encoding.UTF8.GetString(bytes);
    }

    private static bool TryReadInteger(BinaryReader reader, uint type, out long value)
    {
        switch (type)
        {
            case 0: value = reader.ReadByte(); return true;
            case 1: value = reader.ReadSByte(); return true;
            case 2: value = reader.ReadUInt16(); return true;
            case 3: value = reader.ReadInt16(); return true;
            case 4: value = reader.ReadUInt32(); return true;
            case 5: value = reader.ReadInt32(); return true;
            case 10: { var v = reader.ReadUInt64(); value = v > long.MaxValue ? long.MaxValue : (long)v; return true; }
            case 11: value = reader.ReadInt64(); return true;
            default: value = 0; SkipValue(reader, type, 3); return false;
        }
    }

    private static int FixedSize(uint type) => type switch
    {
        0 or 1 or 7 => 1, 2 or 3 => 2, 4 or 5 or 6 => 4, 10 or 11 or 12 => 8, _ => -1
    };

    private static void SkipValue(BinaryReader reader, uint type, uint version)
    {
        var size = FixedSize(type);
        if (size > 0) { Seek(reader, size); return; }
        if (type == 8) { var len = version == 1 ? reader.ReadUInt32() : reader.ReadUInt64(); if (len > MaxStringBytes) throw new InvalidDataException("implausible string length"); Seek(reader, (long)len); return; }
        if (type == 9)
        {
            var elementType = reader.ReadUInt32();
            var count = version == 1 ? reader.ReadUInt32() : reader.ReadUInt64();
            var elementSize = FixedSize(elementType);
            if (elementSize > 0)
            {
                if (count > (ulong)(MaxMetadataBytes / elementSize)) throw new InvalidDataException("implausible array size");
                Seek(reader, (long)count * elementSize); return;
            }
            if (count > 10_000_000) throw new InvalidDataException("implausible array size");
            for (ulong i = 0; i < count; i++) SkipValue(reader, elementType, version);
            return;
        }
        throw new InvalidDataException($"unknown GGUF value type {type}");
    }

    private static void Seek(BinaryReader reader, long bytes)
    {
        var stream = reader.BaseStream;
        if (bytes < 0 || stream.Position + bytes > stream.Length) throw new EndOfStreamException();
        stream.Seek(bytes, SeekOrigin.Current);
    }
}
