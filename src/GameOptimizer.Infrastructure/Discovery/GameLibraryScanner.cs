using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Models;

namespace GameOptimizer.Infrastructure.Discovery;

/// <summary>
/// Kurulu oyunları launcher kayıtlarından (Steam, Epic, GOG, Ubisoft) bulur ve her kurulum klasörünü analiz eder.
/// Tamamen salt-okunur bir işlemdir; sistemde hiçbir şey değiştirmez.
/// Microsoft Store / Xbox oyunları korumalı WindowsApps klasöründe olduğundan taranmaz.
/// </summary>
public sealed class GameLibraryScanner : IGameLibraryScanner
{
    private readonly IReadOnlyList<IGameSource> _sources;
    private readonly GameFolderAnalyzer _analyzer;
    private readonly IAppLogger _log;

    public GameLibraryScanner(IAntiCheatGuard guard, IAppLogger log)
        : this(guard, log, [new SteamSource(log), new EpicSource(log), new GogSource(), new UbisoftSource()])
    {
    }

    internal GameLibraryScanner(IAntiCheatGuard guard, IAppLogger log, IReadOnlyList<IGameSource> sources)
    {
        _sources = sources;
        _analyzer = new GameFolderAnalyzer(guard);
        _log = log;
    }

    public async Task<IReadOnlyList<DiscoveredGame>> ScanAsync(CancellationToken ct = default)
    {
        var entries = new List<GameSourceEntry>();
        foreach (var source in _sources)
        {
            try
            {
                var found = await Task.Run(() => source.Enumerate().ToList(), ct).ConfigureAwait(false);
                entries.AddRange(found);
                _log.Info($"{source.Launcher}: {found.Count} oyun bulundu.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Warn($"{source.Launcher} kütüphanesi taranamadı.", ex);
            }
        }

        // Aynı klasör birden fazla launcher'da görünebilir; ilkini al.
        var unique = entries
            .GroupBy(e => Path.GetFullPath(e.InstallDirectory).TrimEnd('\\'), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        var games = await Task.WhenAll(unique.Select(e => Task.Run(() => Analyze(e), ct))).ConfigureAwait(false);
        return games.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public DiscoveredGame AnalyzeExecutable(string executablePath)
    {
        var exe = Path.GetFullPath(executablePath);
        var dir = Path.GetDirectoryName(exe)!;
        var name = Path.GetFileNameWithoutExtension(exe);
        return Analyze(new GameSourceEntry($"manual:{exe.ToUpperInvariant()}", name, GameLauncher.Manual, dir, exe, null));
    }

    private DiscoveredGame Analyze(GameSourceEntry e)
    {
        try
        {
            var info = _analyzer.Analyze(e.InstallDirectory, e.ExecutablePath, e.Name);
            return new DiscoveredGame(e.SourceId, e.Name, e.Launcher, e.InstallDirectory, info.MainExecutable, e.LaunchUri,
                info.Engine, info.ConfigDirectory, info.HelperProcesses, info.AntiCheats);
        }
        catch (Exception ex)
        {
            _log.Warn($"Oyun klasörü analiz edilemedi: {e.InstallDirectory}", ex);
            return new DiscoveredGame(e.SourceId, e.Name, e.Launcher, e.InstallDirectory, e.ExecutablePath, e.LaunchUri,
                GameEngine.Unknown, null, [], []);
        }
    }
}
