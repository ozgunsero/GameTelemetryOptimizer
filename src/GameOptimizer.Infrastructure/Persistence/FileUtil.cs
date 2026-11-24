using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GameOptimizer.Infrastructure.Persistence;

internal static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };
}

internal static class FileUtil
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>Önce geçici dosyaya yazar, ardından tek bir rename ile hedefin yerine koyar.</summary>
    public static async Task WriteAllTextAtomicAsync(string path, string content, Encoding? encoding = null,
        bool keepPreviousAsBak = false, CancellationToken ct = default)
    {
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(tmp, content, encoding ?? Utf8NoBom, ct).ConfigureAwait(false);
            if (keepPreviousAsBak && File.Exists(path)) File.Copy(path, path + ".bak", overwrite: true);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    public static async Task<string> Sha256Async(string path, CancellationToken ct = default)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    public static T? ReadJson<T>(string path) where T : class
    {
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonDefaults.Options);
    }

    public static Task WriteJsonAsync<T>(string path, T value, bool keepBak = false, CancellationToken ct = default) =>
        WriteAllTextAtomicAsync(path, JsonSerializer.Serialize(value, JsonDefaults.Options), null, keepBak, ct);

    public static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var c in name) sb.Append(invalid.Contains(c) ? '_' : c);
        return sb.ToString();
    }
}
