using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GameOptimizer.Core.Models;

namespace GameOptimizer.Infrastructure.Config;

/// <summary>Metin dosyasını kodlamasını (BOM dahil) ve satır sonu stilini koruyarak okur/yazar.</summary>
internal sealed record TextFileContent(string Text, Encoding Encoding, string NewLine)
{
    public static TextFileContent Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        Encoding encoding;
        int bomLength;

        if (bytes is [0xEF, 0xBB, 0xBF, ..]) { encoding = new UTF8Encoding(true); bomLength = 3; }
        else if (bytes is [0xFF, 0xFE, ..]) { encoding = new UnicodeEncoding(false, true); bomLength = 2; }
        else if (bytes is [0xFE, 0xFF, ..]) { encoding = new UnicodeEncoding(true, true); bomLength = 2; }
        else
        {
            bomLength = 0;
            encoding = IsValidUtf8(bytes) ? new UTF8Encoding(false) : GetAnsiEncoding();
        }

        var text = encoding.GetString(bytes, bomLength, bytes.Length - bomLength);
        var newLine = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : text.Contains('\n') ? "\n" : "\r\n";
        return new TextFileContent(text, encoding, newLine);
    }

    private static bool IsValidUtf8(byte[] bytes)
    {
        try
        {
            _ = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static Encoding GetAnsiEncoding()
    {
        try { return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage); }
        catch { return Encoding.Latin1; }
    }
}

internal interface IConfigDocument
{
    string? GetValue(string? section, string key);
    void SetValue(string? section, string key, string value);
    string Serialize();
}

internal static class ConfigDocumentFactory
{
    public static IConfigDocument Create(ConfigFileFormat format, string text, string newLine, string separator) => format switch
    {
        ConfigFileFormat.Ini => new IniConfigDocument(text, newLine),
        ConfigFileFormat.KeyValue => new KeyValueConfigDocument(text, newLine, separator),
        ConfigFileFormat.Json => new JsonConfigDocument(text),
        _ => throw new NotSupportedException(format.ToString()),
    };
}

/// <summary>
/// Satır koruyan INI düzenleyici: yorumlar, boş satırlar, sıralama ve Unreal'a özgü +Key/-Key satırları aynen kalır.
/// Yalnızca hedeflenen "Key=Value" satırı değiştirilir veya bölüm sonuna eklenir.
/// </summary>
internal sealed class IniConfigDocument : IConfigDocument
{
    private readonly List<string> _lines;
    private readonly string _newLine;
    private readonly bool _endsWithNewLine;

    public IniConfigDocument(string text, string newLine)
    {
        _newLine = newLine;
        _endsWithNewLine = text.EndsWith('\n');
        _lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        if (_endsWithNewLine && _lines.Count > 0 && _lines[^1].Length == 0) _lines.RemoveAt(_lines.Count - 1);
    }

    public string? GetValue(string? section, string key)
    {
        var idx = FindKeyLine(section, key);
        if (idx < 0) return null;
        var line = _lines[idx];
        return line[(line.IndexOf('=') + 1)..].Trim();
    }

    public void SetValue(string? section, string key, string value)
    {
        var newLine = $"{key}={value}";
        var idx = FindKeyLine(section, key);
        if (idx >= 0)
        {
            _lines[idx] = newLine;
            return;
        }

        var (start, end) = FindSection(section);
        if (end < 0)
        {
            // Bölüm yok: dosya sonuna ekle.
            if (_lines.Count > 0 && _lines[^1].Trim().Length > 0) _lines.Add("");
            _lines.Add($"[{section}]");
            _lines.Add(newLine);
            return;
        }

        // Bölümün son boş olmayan satırından sonra ekle.
        var insertAt = end;
        while (insertAt - 1 > start && _lines[insertAt - 1].Trim().Length == 0) insertAt--;
        _lines.Insert(insertAt, newLine);
    }

    public string Serialize() => string.Join(_newLine, _lines) + (_endsWithNewLine ? _newLine : "");

    /// <returns>(başlık satırı indeksi, bölüm sonu [hariç]). Global alan için başlık -1; bölüm yoksa (-1, -1).</returns>
    private (int Start, int End) FindSection(string? section)
    {
        if (string.IsNullOrEmpty(section))
        {
            // Global alan: dosya başından ilk bölüm başlığına kadar.
            var firstHeader = _lines.FindIndex(IsSectionHeader);
            return (-1, firstHeader < 0 ? _lines.Count : firstHeader);
        }

        for (var i = 0; i < _lines.Count; i++)
        {
            if (!IsSectionHeader(_lines[i])) continue;
            var name = _lines[i].Trim()[1..^1].Trim();
            if (!name.Equals(section, StringComparison.OrdinalIgnoreCase)) continue;

            var end = i + 1;
            while (end < _lines.Count && !IsSectionHeader(_lines[end])) end++;
            return (i, end);
        }
        return (-1, -1);
    }

    private int FindKeyLine(string? section, string key)
    {
        var (start, end) = FindSection(section);
        if (end < 0) return -1;
        for (var i = start + 1; i < end; i++)
        {
            var t = _lines[i].TrimStart();
            if (t.Length == 0 || t[0] is ';' or '#' or '+' or '-' or '.' or '!') continue;
            var eq = t.IndexOf('=');
            if (eq <= 0) continue;
            if (t[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) return i;
        }
        return -1;
    }

    private static bool IsSectionHeader(string line)
    {
        var t = line.Trim();
        return t.Length >= 2 && t[0] == '[' && t[^1] == ']';
    }
}

/// <summary>Bölümsüz "key=value" veya "key value" (.cfg) dosyaları.</summary>
internal sealed class KeyValueConfigDocument(string text, string newLine, string separator) : IConfigDocument
{
    private readonly List<string> _lines = text.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').ToList();
    private readonly bool _endsWithNewLine = text.EndsWith('\n');
    private readonly bool _whitespaceSeparated = string.IsNullOrWhiteSpace(separator);

    public string? GetValue(string? section, string key)
    {
        var idx = FindKeyLine(key, out var valueStart);
        return idx < 0 ? null : _lines[idx][valueStart..].Trim();
    }

    public void SetValue(string? section, string key, string value)
    {
        var sep = _whitespaceSeparated ? " " : separator;
        var newLineText = $"{key}{sep}{value}";
        var idx = FindKeyLine(key, out _);
        if (idx >= 0) _lines[idx] = newLineText;
        else _lines.Add(newLineText);
    }

    public string Serialize() => string.Join(newLine, _lines) + (_endsWithNewLine ? newLine : "");

    private int FindKeyLine(string key, out int valueStart)
    {
        valueStart = 0;
        for (var i = 0; i < _lines.Count; i++)
        {
            var line = _lines[i];
            var t = line.TrimStart();
            if (t.Length == 0 || t.StartsWith("//", StringComparison.Ordinal) || t[0] is '#' or ';') continue;

            var offset = line.Length - t.Length;
            var sepIdx = _whitespaceSeparated ? t.IndexOfAny([' ', '\t']) : t.IndexOf(separator, StringComparison.Ordinal);
            if (sepIdx <= 0) continue;
            if (!t[..sepIdx].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) continue;

            valueStart = offset + sepIdx + (_whitespaceSeparated ? 1 : separator.Length);
            return i;
        }
        return -1;
    }
}

/// <summary>Noktalı yol ile JSON düzenleyici ("telemetry.enabled"). Biçimlendirme girintili olarak yeniden yazılır.</summary>
internal sealed class JsonConfigDocument(string text) : IConfigDocument
{
    private readonly JsonNode _root = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    }) ?? new JsonObject();

    public string? GetValue(string? section, string key)
    {
        JsonNode? node = _root;
        foreach (var part in key.Split('.'))
        {
            node = (node as JsonObject)?[part];
            if (node is null) return null;
        }
        return node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node.ToJsonString();
    }

    public void SetValue(string? section, string key, string value)
    {
        var parts = key.Split('.');
        var obj = _root as JsonObject ?? throw new InvalidDataException("JSON kökü bir nesne değil.");
        foreach (var part in parts[..^1])
        {
            if (obj[part] is not JsonObject child)
            {
                child = new JsonObject();
                obj[part] = child;
            }
            obj = child;
        }
        obj[parts[^1]] = ParseLiteral(value);
    }

    public string Serialize() => _root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

    private static JsonNode? ParseLiteral(string value)
    {
        try { return JsonNode.Parse(value); }       // true / false / 0 / "metin"
        catch (JsonException) { return JsonValue.Create(value); }
    }
}
