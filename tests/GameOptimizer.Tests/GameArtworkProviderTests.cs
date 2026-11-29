using GameOptimizer.Core.Models;
using GameOptimizer.Infrastructure.Discovery;
using GameOptimizer.Infrastructure.Persistence;

namespace GameOptimizer.Tests;

public sealed class GameArtworkProviderTests : IDisposable
{
    private readonly TempDir _root = new();
    private readonly TempDir _steamCache = new();
    private readonly TempDir _game = new();

    public void Dispose()
    {
        _root.Dispose();
        _steamCache.Dispose();
        _game.Dispose();
    }

    private static void Touch(string path, DateTime time)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
        File.SetLastWriteTimeUtc(path, time);
    }

    private DiscoveredGame Game(string sourceId, string? exe = null) =>
        new(sourceId, "Oyun", GameLauncher.Steam, _game.Path, exe, null, GameEngine.Unknown, null, [], []);

    private GameArtworkProvider Provider() => new(new AppPaths(_root.Path), new NullLogger(), _steamCache.Path);

    [Fact]
    public void Steam_cache_picks_newest_file_including_hash_subfolders()
    {
        var dir = Path.Combine(_steamCache.Path, "3489700");
        Touch(Path.Combine(dir, "library_header.jpg"), new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Touch(Path.Combine(dir, "3fef887c", "library_header.jpg"), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Touch(Path.Combine(dir, "7f886b63", "library_hero.jpg"), DateTime.UtcNow);
        Touch(Path.Combine(dir, "291969d6", "logo.png"), DateTime.UtcNow);

        var art = Provider().Resolve(Game("steam:3489700"));

        Assert.Equal(ArtworkSource.SteamLibraryCache, art.Source);
        Assert.EndsWith(Path.Combine("3fef887c", "library_header.jpg"), art.ThumbnailPath);
        Assert.EndsWith("library_hero.jpg", art.HeroPath);
        Assert.EndsWith("logo.png", art.LogoPath);
    }

    [Fact]
    public void Custom_image_overrides_steam_and_can_be_reset()
    {
        Touch(Path.Combine(_steamCache.Path, "10", "library_header.jpg"), DateTime.UtcNow);
        var custom = Path.Combine(_game.Path, "kapak.png");
        Touch(custom, DateTime.UtcNow);
        var provider = Provider();

        provider.SetCustom("steam:10", custom);
        var art = provider.Resolve(Game("steam:10"));
        Assert.Equal(ArtworkSource.Custom, art.Source);
        Assert.StartsWith(_root.Path, art.ThumbnailPath); // kopyalandı; orijinal dosyaya bağlı değil
        File.Delete(custom);
        Assert.True(File.Exists(provider.Resolve(Game("steam:10")).ThumbnailPath));

        provider.ClearCustom("steam:10");
        Assert.Equal(ArtworkSource.SteamLibraryCache, provider.Resolve(Game("steam:10")).Source);
    }

    [Fact]
    public void Non_steam_game_falls_back_to_executable_icon()
    {
        var exe = Path.Combine(_game.Path, "Game.exe");
        Touch(exe, DateTime.UtcNow);
        var art = Provider().Resolve(Game("epic:Fortnite", exe));
        Assert.Equal(ArtworkSource.ExecutableIcon, art.Source);
        Assert.Equal(exe, art.IconExecutablePath);
    }

    [Theory]
    [InlineData("kapak.exe")]
    [InlineData("kapak.svg")]
    public void Unsupported_custom_file_types_are_rejected(string name)
    {
        var file = Path.Combine(_game.Path, name);
        Touch(file, DateTime.UtcNow);
        Assert.Throws<InvalidOperationException>(() => Provider().SetCustom("steam:1", file));
    }

    [Fact]
    public void Path_like_steam_ids_are_ignored()
    {
        Touch(Path.Combine(_steamCache.Path, "..", "library_header.jpg"), DateTime.UtcNow);
        Assert.Equal(ArtworkSource.None, Provider().Resolve(Game(@"steam:..\..")).Source);
    }
}
