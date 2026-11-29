using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Models;
using GameOptimizer.Infrastructure.Persistence;

namespace GameOptimizer.Infrastructure.Discovery;

/// <summary>
/// Oyun görsellerini YALNIZCA yerel dosyalardan bulur (ağ erişimi yok):
///  1. Kullanıcının elle seçtiği görsel: %ProgramData%\GameTelemetryOptimizer\artwork\custom\&lt;anahtar&gt;.&lt;uzantı&gt;
///  2. Steam: &lt;Steam&gt;\appcache\librarycache\&lt;appid&gt;\ (dosyalar doğrudan ya da özet adlı alt klasörlerde;
///     aynı dosyanın birden çok sürümü varsa en yenisi alınır)
///  3. Diğer launcher'lar / bulunamazsa: oyunun exe ikonu (sunum katmanında çıkarılır)
/// </summary>
public sealed partial class GameArtworkProvider : IGameArtworkProvider
{
    public static readonly string[] AllowedImageExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".webp", ".ico"];
    private const long MaxCustomImageBytes = 15 * 1024 * 1024;

    private readonly string _customDir;
    private readonly string? _steamCache;
    private readonly IAppLogger _log;

    public GameArtworkProvider(AppPaths paths, IAppLogger log) : this(paths, log, FindSteamCache()) { }

    internal GameArtworkProvider(AppPaths paths, IAppLogger log, string? steamLibraryCache)
    {
        _customDir = Path.Combine(paths.Root, "artwork", "custom");
        _steamCache = steamLibraryCache;
        _log = log;
    }

    public GameArtwork Resolve(DiscoveredGame game)
    {
        var custom = FindCustom(game.SourceId);
        if (custom is not null) return new GameArtwork(ArtworkSource.Custom, custom, custom, null, game.ExecutablePath);

        if (_steamCache is not null && game.SourceId.StartsWith("steam:", StringComparison.Ordinal))
        {
            var appId = game.SourceId["steam:".Length..];
            if (AppIdRegex().IsMatch(appId))
            {
                var dir = Path.Combine(_steamCache, appId);
                if (Directory.Exists(dir))
                {
                    var header = Newest(dir, "library_header.jpg") ?? Newest(dir, "header.jpg");
                    var hero = Newest(dir, "library_hero.jpg");
                    var logo = Newest(dir, "logo.png");
                    if (header is not null || hero is not null)
                        return new GameArtwork(ArtworkSource.SteamLibraryCache, header ?? hero, hero ?? header, logo, game.ExecutablePath);
                }
            }
        }

        return game.ExecutablePath is not null && File.Exists(game.ExecutablePath)
            ? new GameArtwork(ArtworkSource.ExecutableIcon, null, null, null, game.ExecutablePath)
            : GameArtwork.None;
    }

    public void SetCustom(string sourceId, string imagePath)
    {
        var info = new FileInfo(imagePath);
        if (!info.Exists) throw new FileNotFoundException("Görsel bulunamadı.", imagePath);
        var ext = info.Extension.ToLowerInvariant();
        if (!AllowedImageExtensions.Contains(ext))
            throw new InvalidOperationException($"Desteklenmeyen görsel türü: {ext}. İzin verilenler: {string.Join(", ", AllowedImageExtensions)}");
        if (info.Length > MaxCustomImageBytes) throw new InvalidOperationException("Görsel 15 MB'tan büyük olamaz.");

        Directory.CreateDirectory(_customDir);
        ClearCustom(sourceId);
        var target = Path.Combine(_customDir, Key(sourceId) + ext);
        File.Copy(info.FullName, target, overwrite: true);
        _log.Info($"Özel oyun görseli ayarlandı: {sourceId}");
    }

    public void ClearCustom(string sourceId)
    {
        if (!Directory.Exists(_customDir)) return;
        foreach (var f in Directory.EnumerateFiles(_customDir, Key(sourceId) + ".*")) File.Delete(f);
    }

    private string? FindCustom(string sourceId) =>
        Directory.Exists(_customDir)
            ? Directory.EnumerateFiles(_customDir, Key(sourceId) + ".*")
                .FirstOrDefault(f => AllowedImageExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
            : null;

    /// <summary>Kaynak kimliğinden dosya adına güvenli anahtar (yol karakterleri içermez).</summary>
    private static string Key(string sourceId) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sourceId)))[..32].ToLowerInvariant();

    private static string? Newest(string dir, string fileName) =>
        Directory.EnumerateFiles(dir, fileName, new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true })
            .Select(f => new FileInfo(f))
            .Where(f => f.Length > 0)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => f.FullName)
            .FirstOrDefault();

    private static string? FindSteamCache()
    {
        var steam = SteamSource.FindSteamPath();
        if (steam is null) return null;
        var cache = Path.Combine(steam, "appcache", "librarycache");
        return Directory.Exists(cache) ? cache : null;
    }

    [GeneratedRegex("^[0-9]{1,10}$")]
    private static partial Regex AppIdRegex();
}
