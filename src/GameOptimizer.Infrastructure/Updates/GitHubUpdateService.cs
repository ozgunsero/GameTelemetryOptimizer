using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Models;
using GameOptimizer.Infrastructure.Persistence;

namespace GameOptimizer.Infrastructure.Updates;

/// <summary>
/// GitHub Release'leri üzerinden güncelleme.
///
/// Güvenlik kuralları:
///  - Yalnızca sabit depo (ozgunsero/GameTelemetryOptimizer) sorgulanır; adres yapılandırmadan okunmaz.
///  - Yalnızca HTTPS ve GitHub alan adları (yönlendirme sonrası dahil) kabul edilir.
///  - İndirilen dosya, GitHub API'nin verdiği SHA-256 özeti ve boyutla doğrulanmadan kullanılmaz;
///    ayrıca dosya içindeki ürün sürümü Release etiketiyle eşleşmelidir.
///  - Taslak (draft) ve ön sürümler (prerelease) yok sayılır.
///  - İsteğe kişisel veri eklenmez; yalnızca genel bir User-Agent gönderilir.
/// </summary>
public sealed partial class GitHubUpdateService : IUpdateService, IDisposable
{
    public const string Owner = "ozgunsero";
    public const string Repository = "GameTelemetryOptimizer";
    private static readonly Uri LatestReleaseApi = new($"https://api.github.com/repos/{Owner}/{Repository}/releases/latest");

    private static readonly HashSet<string> AllowedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "api.github.com", "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com",
    };

    private const long MaxAssetBytes = 300L * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly AppPaths _paths;
    private readonly IAppLogger _log;
    private readonly string? _executablePath;

    public GitHubUpdateService(AppPaths paths, IAppLogger log)
        : this(paths, log, new HttpClientHandler { AllowAutoRedirect = true }, Environment.ProcessPath, DetectSingleFile(), CurrentAppVersion())
    {
    }

    internal GitHubUpdateService(AppPaths paths, IAppLogger log, HttpMessageHandler handler, string? executablePath,
        bool isSingleFile, Version currentVersion)
    {
        _paths = paths;
        _log = log;
        _executablePath = executablePath;
        CurrentVersion = currentVersion;
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("GameTelemetryOptimizer-Updater",
            currentVersion.ToString(3)));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        SelfUpdateBlockReason = !isSingleFile
            ? "Bu bir geliştirme derlemesi; yalnızca tek dosyalık release exe'si kendini güncelleyebilir."
            : executablePath is null || !File.Exists(executablePath)
                ? "Çalışan exe dosyası bulunamadı."
                : null;
    }

    public Version CurrentVersion { get; }
    public string ReleasesPageUrl => $"https://github.com/{Owner}/{Repository}/releases";
    public bool CanSelfUpdate => SelfUpdateBlockReason is null;
    public string? SelfUpdateBlockReason { get; }

    // ======================================================================== denetleme

    public async Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await _http.GetAsync(LatestReleaseApi, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return UpdateCheckResult.Fail("GitHub'da yayınlanmış sürüm bulunamadı (depo özel olabilir).");
            if (response.StatusCode == HttpStatusCode.Forbidden)
                return UpdateCheckResult.Fail("GitHub istek sınırına ulaşıldı; daha sonra tekrar denenecek.");
            response.EnsureSuccessStatusCode();

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var result = ParseLatestRelease(json, CurrentVersion);
            _log.Info($"Güncelleme denetimi: {result.Message}");
            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _log.Warn("Güncelleme denetlenemedi.", ex);
            return UpdateCheckResult.Fail("Güncelleme sunucusuna ulaşılamadı.");
        }
    }

    /// <summary>GitHub "latest release" yanıtını yorumlar (testlerde doğrudan kullanılır).</summary>
    internal static UpdateCheckResult ParseLatestRelease(string json, Version current)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (Bool(root, "draft") || Bool(root, "prerelease"))
            return new UpdateCheckResult(UpdateCheckStatus.UpToDate, null, "Son yayın bir ön sürüm; yok sayıldı.");

        var tag = Str(root, "tag_name") ?? "";
        if (!TryParseVersion(tag, out var latest))
            return UpdateCheckResult.Fail($"Sürüm etiketi anlaşılamadı: {tag}");
        if (latest <= Normalize(current))
            return new UpdateCheckResult(UpdateCheckStatus.UpToDate, null, $"Güncel (v{Normalize(current).ToString(3)}).");

        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return UpdateCheckResult.Fail($"v{latest.ToString(3)} sürümünde indirilebilir dosya yok.");

        foreach (var asset in assets.EnumerateArray())
        {
            var name = Str(asset, "name") ?? "";
            var m = AssetNameRegex().Match(name);
            if (!m.Success || !TryParseVersion(m.Groups[1].Value, out var assetVersion) || assetVersion != latest) continue;

            var url = Str(asset, "browser_download_url");
            var digest = Str(asset, "digest");
            var size = asset.TryGetProperty("size", out var s) && s.TryGetInt64(out var sz) ? sz : 0;
            if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsAllowed(uri))
                return UpdateCheckResult.Fail("İndirme adresi güvenilir değil.");
            if (digest is null || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                return UpdateCheckResult.Fail("Yeni sürüm için doğrulama özeti (SHA-256) yok; güncelleme yapılmadı.");
            if (size <= 0 || size > MaxAssetBytes)
                return UpdateCheckResult.Fail("Yeni sürüm dosyasının boyutu beklenmedik.");

            var page = Str(root, "html_url");
            if (page is null || !page.StartsWith($"https://github.com/{Owner}/{Repository}/", StringComparison.OrdinalIgnoreCase))
                page = $"https://github.com/{Owner}/{Repository}/releases";

            DateTimeOffset? published = DateTimeOffset.TryParse(Str(root, "published_at"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var p) ? p : null;

            var info = new UpdateInfo(latest, tag, Str(root, "body"), published, page, name, uri, size,
                digest["sha256:".Length..].ToUpperInvariant());
            return new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, info, $"Yeni sürüm var: v{latest.ToString(3)}.");
        }

        return UpdateCheckResult.Fail($"v{latest.ToString(3)} sürümünde tek dosyalık exe bulunamadı.");
    }

    // ======================================================================== indirme + doğrulama

    public async Task<string> DownloadAsync(UpdateInfo update, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (!IsAllowed(update.AssetUrl)) throw new InvalidOperationException("İndirme adresi güvenilir değil.");

        var dir = Path.Combine(_paths.Root, "updates");
        Directory.CreateDirectory(dir);
        var partial = Path.Combine(dir, $"GameTelemetryOptimizer-v{update.Version.ToString(3)}.download");
        var final = Path.ChangeExtension(partial, ".exe");
        foreach (var f in new[] { partial, final }) if (File.Exists(f)) File.Delete(f);

        using (var response = await _http.GetAsync(update.AssetUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            // Yönlendirme sonrası son adres de GitHub'a ait olmalı.
            if (response.RequestMessage?.RequestUri is { } finalUri && !IsAllowed(finalUri))
                throw new InvalidOperationException($"İndirme beklenmeyen bir sunucuya yönlendirildi: {finalUri.Host}");

            await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var target = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > update.AssetSize) throw new InvalidDataException("İndirilen dosya beklenenden büyük.");
                await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                progress?.Report((double)total / update.AssetSize);
            }
        }

        try
        {
            VerifyDownloadedFile(partial, update);
            File.Move(partial, final);
            _log.Info($"Güncelleme indirildi ve doğrulandı: {update.AssetName}");
            return final;
        }
        catch
        {
            File.Delete(partial);
            throw;
        }
    }

    internal static void VerifyDownloadedFile(string path, UpdateInfo update)
    {
        var info = new FileInfo(path);
        if (info.Length != update.AssetSize)
            throw new InvalidDataException($"Dosya boyutu uyuşmuyor ({info.Length} ≠ {update.AssetSize}).");

        string hash;
        using (var fs = File.OpenRead(path)) hash = Convert.ToHexString(SHA256.HashData(fs));
        if (!string.Equals(hash, update.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("SHA-256 özeti uyuşmuyor; dosya bozuk ya da değiştirilmiş. Güncelleme yapılmadı.");

        using (var fs = File.OpenRead(path))
        {
            if (fs.ReadByte() != 'M' || fs.ReadByte() != 'Z') throw new InvalidDataException("İndirilen dosya bir Windows uygulaması değil.");
        }

        var product = FileVersionInfo.GetVersionInfo(path).ProductVersion;
        if (!TryParseVersion(product ?? "", out var fileVersion) || fileVersion != update.Version)
            throw new InvalidDataException($"Dosyanın sürümü ({product}) Release etiketiyle (v{update.Version.ToString(3)}) eşleşmiyor.");
    }

    // ======================================================================== değiştirme

    public string ReplaceRunningExecutable(string verifiedNewExe)
    {
        if (!CanSelfUpdate || _executablePath is null) throw new InvalidOperationException(SelfUpdateBlockReason);
        SwapFiles(_executablePath, verifiedNewExe);
        _log.Info($"Uygulama güncellendi: {_executablePath}");
        return _executablePath;
    }

    /// <summary>
    /// Çalışan exe'nin üzerine yazılamaz ama yeniden adlandırılabilir: mevcut → ".old", yeni → mevcut ad.
    /// İkinci adım başarısız olursa ilk adım geri alınır.
    /// </summary>
    internal static void SwapFiles(string currentExe, string newExe)
    {
        var old = currentExe + ".old";
        if (File.Exists(old)) File.Delete(old);
        File.Move(currentExe, old);
        try
        {
            File.Move(newExe, currentExe);
        }
        catch
        {
            File.Move(old, currentExe);
            throw;
        }
    }

    public void CleanupAfterUpdate()
    {
        try
        {
            if (_executablePath is not null && File.Exists(_executablePath + ".old")) File.Delete(_executablePath + ".old");
            var dir = Path.Combine(_paths.Root, "updates");
            if (Directory.Exists(dir))
                foreach (var f in Directory.EnumerateFiles(dir)) File.Delete(f);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Eski süreç henüz kapanmamış olabilir; bir sonraki açılışta tekrar denenir.
            _log.Warn("Güncelleme artıkları temizlenemedi; sonraki açılışta denenecek.", ex);
        }
    }

    public void Dispose() => _http.Dispose();

    // ======================================================================== yardımcılar

    private static bool IsAllowed(Uri uri) => uri.Scheme == Uri.UriSchemeHttps && AllowedHosts.Contains(uri.Host);

    internal static bool TryParseVersion(string text, out Version version)
    {
        version = new Version(0, 0, 0);
        var t = text.Trim().TrimStart('v', 'V');
        var plus = t.IndexOfAny(['+', '-']);
        if (plus >= 0) t = t[..plus];
        if (!Version.TryParse(t, out var v)) return false;
        version = Normalize(v);
        return true;
    }

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));

    private static Version CurrentAppVersion() =>
        Normalize(System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(0, 0, 0));

    /// <summary>Tek dosyalık (single-file) yayında derlemeler diskte ayrı dosya olarak bulunmaz; Location boş döner.</summary>
    private static bool DetectSingleFile() => string.IsNullOrEmpty(typeof(GitHubUpdateService).Assembly.Location);

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    [GeneratedRegex(@"^GameTelemetryOptimizer-v(\d+\.\d+\.\d+)-win-x64\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex AssetNameRegex();
}
