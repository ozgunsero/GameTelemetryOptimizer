using System.Net;
using System.Security.Cryptography;
using GameOptimizer.Core.Models;
using GameOptimizer.Infrastructure.Persistence;
using GameOptimizer.Infrastructure.Updates;

namespace GameOptimizer.Tests;

public sealed class UpdateServiceTests : IDisposable
{
    private readonly TempDir _dir = new();
    public void Dispose() => _dir.Dispose();

    private static string Release(string tag, string assetName, string? digest = "sha256:ABCD", string host = "github.com",
        bool prerelease = false, long size = 1000) => $$"""
        {
          "tag_name": "{{tag}}", "draft": false, "prerelease": {{(prerelease ? "true" : "false")}},
          "html_url": "https://github.com/ozgunsero/GameTelemetryOptimizer/releases/tag/{{tag}}",
          "published_at": "2026-12-01T10:00:00Z", "body": "Notlar",
          "assets": [
            { "name": "{{assetName}}", "size": {{size}},
              {{(digest is null ? "" : $"\"digest\": \"{digest}\",")}}
              "browser_download_url": "https://{{host}}/ozgunsero/GameTelemetryOptimizer/releases/download/{{tag}}/{{assetName}}" }
          ]
        }
        """;

    private static readonly Version Current = new(0, 2, 0);

    [Fact]
    public void Newer_release_with_verified_asset_is_offered()
    {
        var r = GitHubUpdateService.ParseLatestRelease(Release("v0.3.0", "GameTelemetryOptimizer-v0.3.0-win-x64.exe"), Current);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, r.Status);
        Assert.Equal(new Version(0, 3, 0), r.Update!.Version);
        Assert.Equal("ABCD", r.Update.Sha256);
    }

    [Theory]
    [InlineData("v0.2.0")]
    [InlineData("v0.1.9")]
    public void Same_or_older_release_is_up_to_date(string tag) =>
        Assert.Equal(UpdateCheckStatus.UpToDate,
            GitHubUpdateService.ParseLatestRelease(Release(tag, $"GameTelemetryOptimizer-{tag}-win-x64.exe"), Current).Status);

    [Fact]
    public void Prerelease_is_ignored() =>
        Assert.Equal(UpdateCheckStatus.UpToDate, GitHubUpdateService.ParseLatestRelease(
            Release("v9.0.0", "GameTelemetryOptimizer-v9.0.0-win-x64.exe", prerelease: true), Current).Status);

    [Fact]
    public void Release_without_checksum_is_rejected() =>
        Assert.Equal(UpdateCheckStatus.Failed, GitHubUpdateService.ParseLatestRelease(
            Release("v0.3.0", "GameTelemetryOptimizer-v0.3.0-win-x64.exe", digest: null), Current).Status);

    [Fact]
    public void Untrusted_download_host_is_rejected() =>
        Assert.Equal(UpdateCheckStatus.Failed, GitHubUpdateService.ParseLatestRelease(
            Release("v0.3.0", "GameTelemetryOptimizer-v0.3.0-win-x64.exe", host: "evil.example.com"), Current).Status);

    [Fact]
    public void Asset_for_a_different_version_is_not_used() =>
        Assert.Equal(UpdateCheckStatus.Failed, GitHubUpdateService.ParseLatestRelease(
            Release("v0.3.0", "GameTelemetryOptimizer-v0.2.0-win-x64.exe"), Current).Status);

    [Theory]
    [InlineData("v0.3.0", "0.3.0")]
    [InlineData("0.3.0+abc123", "0.3.0")]
    [InlineData("V1.2", "1.2.0")]
    public void Version_tags_are_normalized(string text, string expected)
    {
        Assert.True(GitHubUpdateService.TryParseVersion(text, out var v));
        Assert.Equal(Version.Parse(expected), v);
    }

    [Fact]
    public void Swap_replaces_running_exe_and_keeps_old_copy()
    {
        var current = Path.Combine(_dir.Path, "Uygulama.exe");
        var fresh = Path.Combine(_dir.Path, "yeni.exe");
        File.WriteAllText(current, "eski");
        File.WriteAllText(fresh, "yeni");

        GitHubUpdateService.SwapFiles(current, fresh);

        Assert.Equal("yeni", File.ReadAllText(current));
        Assert.Equal("eski", File.ReadAllText(current + ".old"));
        Assert.False(File.Exists(fresh));
    }

    [Fact]
    public void Swap_failure_restores_original_exe()
    {
        var current = Path.Combine(_dir.Path, "Uygulama.exe");
        File.WriteAllText(current, "eski");

        Assert.ThrowsAny<IOException>(() => GitHubUpdateService.SwapFiles(current, Path.Combine(_dir.Path, "yok.exe")));

        Assert.Equal("eski", File.ReadAllText(current));
        Assert.False(File.Exists(current + ".old"));
    }

    /// <summary>Gerçek bir PE dosyası (ürün sürümü bu depodaki sürüm) üzerinden indirme + doğrulama.</summary>
    [Fact]
    public async Task Download_verifies_hash_size_and_product_version()
    {
        var sample = typeof(GitHubUpdateService).Assembly.Location; // GameOptimizer.Infrastructure.dll: MZ + ProductVersion
        var bytes = await File.ReadAllBytesAsync(sample);
        var version = Version.Parse(System.Diagnostics.FileVersionInfo.GetVersionInfo(sample).ProductVersion!);
        var hash = Convert.ToHexString(SHA256.HashData(bytes));

        using var service = Service(bytes);
        var good = new UpdateInfo(version, "v" + version.ToString(3), null, null, "https://github.com/x", "a.exe",
            new Uri("https://github.com/ozgunsero/GameTelemetryOptimizer/releases/download/a.exe"), bytes.Length, hash);

        var path = await service.DownloadAsync(good);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));

        var tampered = good with { Sha256 = new string('0', 64) };
        await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadAsync(tampered));

        var wrongVersion = good with { Version = new Version(9, 9, 9) };
        await Assert.ThrowsAsync<InvalidDataException>(() => service.DownloadAsync(wrongVersion));
    }

    [Fact]
    public void Development_build_cannot_self_update()
    {
        using var service = new GitHubUpdateService(new AppPaths(_dir.Path), new NullLogger(), new FakeHandler([]),
            Path.Combine(_dir.Path, "x.exe"), isSingleFile: false, Current);
        Assert.False(service.CanSelfUpdate);
        Assert.Throws<InvalidOperationException>(() => service.ReplaceRunningExecutable("y.exe"));
    }

    /// <summary>
    /// Gerçek GitHub'a karşı uçtan uca: kendini eski sürüm sanan bir "çalışan exe" kopyası son Release'i bulur,
    /// indirir, doğrular ve kendi yerine koyar. Ağ gerektirir; normal turda çalışmaz:
    ///   dotnet test --filter "Category=Network"
    /// </summary>
    [Fact]
    [Trait("Category", "Network")]
    public async Task End_to_end_update_from_real_github_release()
    {
        if (Environment.GetEnvironmentVariable("GTO_NETWORK_TESTS") != "1") return;

        var runningExe = Path.Combine(_dir.Path, "Masaustu", "GameTelemetryOptimizer.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(runningExe)!);
        await File.WriteAllTextAsync(runningExe, "eski sürüm yer tutucusu");

        using var service = new GitHubUpdateService(new AppPaths(Path.Combine(_dir.Path, "data")), new NullLogger(),
            new HttpClientHandler { AllowAutoRedirect = true }, runningExe, isSingleFile: true, new Version(0, 2, 9));

        var check = await service.CheckAsync();
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, check.Status);

        var downloaded = await service.DownloadAsync(check.Update!);
        var exe = service.ReplaceRunningExecutable(downloaded);

        Assert.Equal(runningExe, exe);
        Assert.Equal(check.Update!.Version.ToString(3), System.Diagnostics.FileVersionInfo.GetVersionInfo(exe).ProductVersion);
        Assert.Equal("eski sürüm yer tutucusu", await File.ReadAllTextAsync(exe + ".old"));

        service.CleanupAfterUpdate();
        Assert.False(File.Exists(exe + ".old"));
        Assert.True(File.Exists(exe));
    }

    private GitHubUpdateService Service(byte[] payload) =>
        new(new AppPaths(_dir.Path), new NullLogger(), new FakeHandler(payload), Path.Combine(_dir.Path, "x.exe"), true, Current);

    private sealed class FakeHandler(byte[] payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(payload),
            });
    }
}
