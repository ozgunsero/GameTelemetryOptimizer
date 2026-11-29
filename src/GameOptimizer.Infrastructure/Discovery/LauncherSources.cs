using System.Globalization;
using System.Text.Json;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Models;
using Microsoft.Win32;

namespace GameOptimizer.Infrastructure.Discovery;

/// <summary>Bir launcher'ın kayıtlarından okunan ham oyun girdisi (henüz klasör analizi yapılmamış).</summary>
internal sealed record GameSourceEntry(
    string SourceId, string Name, GameLauncher Launcher, string InstallDirectory, string? ExecutablePath, string? LaunchUri);

internal interface IGameSource
{
    GameLauncher Launcher { get; }
    IEnumerable<GameSourceEntry> Enumerate();
}

/// <summary>
/// Steam: kayıt defterinden Steam yolu → steamapps\libraryfolders.vdf → her kütüphanedeki appmanifest_*.acf.
/// Yalnızca tam kurulu (StateFlags &amp; 4) uygulamalar; redistributable / runtime araçları atlanır.
/// </summary>
internal sealed class SteamSource(IAppLogger log, string? steamPathOverride = null) : IGameSource
{
    private const int StateFullyInstalled = 4;
    private static readonly HashSet<string> ExcludedAppIds = ["228980", "1070560", "1391110", "1628350", "1493710", "2180100"];
    private static readonly string[] ExcludedNameFragments = ["redistributable", "steam linux runtime", "proton", "steamworks"];

    public GameLauncher Launcher => GameLauncher.Steam;

    public IEnumerable<GameSourceEntry> Enumerate()
    {
        var steamPath = steamPathOverride ?? FindSteamPath();
        if (steamPath is null || !Directory.Exists(steamPath)) yield break;

        foreach (var library in GetLibraries(steamPath))
        {
            var steamApps = Path.Combine(library, "steamapps");
            if (!Directory.Exists(steamApps)) continue;

            foreach (var manifest in Directory.EnumerateFiles(steamApps, "appmanifest_*.acf"))
            {
                GameSourceEntry? entry = null;
                try { entry = ReadManifest(steamApps, manifest); }
                catch (Exception ex) { log.Warn($"Steam manifest okunamadı: {manifest}", ex); }
                if (entry is not null) yield return entry;
            }
        }
    }

    private static GameSourceEntry? ReadManifest(string steamApps, string manifestPath)
    {
        var app = KeyValuesParser.Parse(File.ReadAllText(manifestPath))["AppState"];
        var appId = app?.GetString("appid");
        var name = app?.GetString("name");
        var installDir = app?.GetString("installdir");
        if (appId is null || name is null || installDir is null) return null;

        if (int.TryParse(app!.GetString("StateFlags"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var flags) &&
            (flags & StateFullyInstalled) == 0)
            return null;
        if (ExcludedAppIds.Contains(appId) ||
            ExcludedNameFragments.Any(f => name.Contains(f, StringComparison.OrdinalIgnoreCase)))
            return null;

        var dir = Path.Combine(steamApps, "common", installDir);
        if (!Directory.Exists(dir)) return null;
        return new GameSourceEntry($"steam:{appId}", name, GameLauncher.Steam, dir, null, $"steam://rungameid/{appId}");
    }

    internal static IEnumerable<string> GetLibraries(string steamPath)
    {
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(steamPath) };
        var vdf = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
        if (File.Exists(vdf))
        {
            var root = KeyValuesParser.Parse(File.ReadAllText(vdf))["libraryfolders"];
            foreach (var folder in root?.Children.Values ?? Enumerable.Empty<KvNode>())
            {
                // Yeni biçim: { "path" "..." }, eski biçim: "1" "D:\\SteamLibrary"
                var path = folder.GetString("path") ?? folder.Value;
                if (!string.IsNullOrWhiteSpace(path) && Path.IsPathRooted(path)) libraries.Add(Path.GetFullPath(path));
            }
        }
        return libraries;
    }

    internal static string? FindSteamPath()
    {
        using var user = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
        if (user?.GetValue("SteamPath") is string p && p.Length > 0) return Path.GetFullPath(p);
        using var machine = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Valve\Steam");
        return machine?.GetValue("InstallPath") as string;
    }
}

/// <summary>Epic Games: %ProgramData%\Epic\EpicGamesLauncher\Data\Manifests\*.item (JSON).</summary>
internal sealed class EpicSource(IAppLogger log) : IGameSource
{
    public GameLauncher Launcher => GameLauncher.Epic;

    public IEnumerable<GameSourceEntry> Enumerate()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (!Directory.Exists(dir)) yield break;

        foreach (var file in Directory.EnumerateFiles(dir, "*.item"))
        {
            GameSourceEntry? entry = null;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var r = doc.RootElement;
                string? S(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                bool B(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

                var install = S("InstallLocation");
                if (install is not null && Directory.Exists(install) && !B("bIsIncompleteInstall"))
                {
                    var exe = S("LaunchExecutable") is { Length: > 0 } le ? Path.Combine(install, le) : null;
                    var ns = S("CatalogNamespace");
                    var item = S("CatalogItemId");
                    var app = S("AppName");
                    var uri = ns is null || item is null || app is null
                        ? null
                        : $"com.epicgames.launcher://apps/{Uri.EscapeDataString(ns)}%3A{Uri.EscapeDataString(item)}%3A{Uri.EscapeDataString(app)}?action=launch&silent=true";
                    entry = new GameSourceEntry($"epic:{app}", S("DisplayName") ?? Path.GetFileName(install), GameLauncher.Epic,
                        install, exe is not null && File.Exists(exe) ? exe : null, uri);
                }
            }
            catch (Exception ex)
            {
                log.Warn($"Epic manifest okunamadı: {file}", ex);
            }
            if (entry is not null) yield return entry;
        }
    }
}

/// <summary>GOG: HKLM\SOFTWARE\WOW6432Node\GOG.com\Games\&lt;id&gt; (gameName, path, exe).</summary>
internal sealed class GogSource : IGameSource
{
    public GameLauncher Launcher => GameLauncher.Gog;

    public IEnumerable<GameSourceEntry> Enumerate()
    {
        using var games = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\GOG.com\Games");
        if (games is null) yield break;
        foreach (var id in games.GetSubKeyNames())
        {
            using var key = games.OpenSubKey(id);
            var path = key?.GetValue("path") as string;
            if (path is null || !Directory.Exists(path)) continue;
            var exe = key!.GetValue("exe") as string;
            if (exe is not null && !Path.IsPathRooted(exe)) exe = Path.Combine(path, exe);
            yield return new GameSourceEntry($"gog:{id}", key.GetValue("gameName") as string ?? Path.GetFileName(path),
                GameLauncher.Gog, path, exe is not null && File.Exists(exe) ? exe : null, null);
        }
    }
}

/// <summary>Ubisoft Connect: HKLM\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\&lt;id&gt;\InstallDir.</summary>
internal sealed class UbisoftSource : IGameSource
{
    public GameLauncher Launcher => GameLauncher.Ubisoft;

    public IEnumerable<GameSourceEntry> Enumerate()
    {
        using var installs = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs");
        if (installs is null) yield break;
        foreach (var id in installs.GetSubKeyNames())
        {
            using var key = installs.OpenSubKey(id);
            if (key?.GetValue("InstallDir") is not string dir) continue;
            dir = Path.GetFullPath(dir.Replace('/', '\\'));
            if (!Directory.Exists(dir)) continue;
            yield return new GameSourceEntry($"ubisoft:{id}", new DirectoryInfo(dir).Name, GameLauncher.Ubisoft, dir, null,
                $"uplay://launch/{id}/0");
        }
    }
}
