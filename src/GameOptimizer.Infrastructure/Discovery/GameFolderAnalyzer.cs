using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Catalog;
using GameOptimizer.Core.Models;

namespace GameOptimizer.Infrastructure.Discovery;

internal sealed record GameFolderInfo(
    string? MainExecutable,
    GameEngine Engine,
    string? ConfigDirectory,
    IReadOnlyList<string> HelperProcesses,
    IReadOnlyList<string> AntiCheats);

/// <summary>
/// Kurulum klasörünü yalnızca OKUYARAK analiz eder: ana exe, motor, anti-cheat varlığı, hata raporlayıcılar
/// ve Unreal kullanıcı yapılandırma klasörü. Hiçbir dosyaya yazmaz, hiçbir exe'yi çalıştırmaz.
/// </summary>
internal sealed class GameFolderAnalyzer(IAntiCheatGuard guard)
{
    private const int MaxExecutables = 3000;

    private static readonly EnumerationOptions ExeSearch = new()
    {
        RecurseSubdirectories = true,
        MaxRecursionDepth = 5,
        IgnoreInaccessible = true,
        MatchCasing = MatchCasing.CaseInsensitive,
        AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Offline,
    };

    // Klasör/dosya adında geçerse gösterilecek anti-cheat etiketi.
    private static readonly (string Fragment, string Label)[] AntiCheatMarkers =
    [
        ("easyanticheat", "EasyAntiCheat"), ("battleye", "BattlEye"), ("beservice", "BattlEye"),
        ("vanguard", "Riot Vanguard"), ("faceit", "FACEIT"), ("eaanticheat", "EA Javelin"), ("javelin", "EA Javelin"),
        ("punkbuster", "PunkBuster"), ("pnkbstr", "PunkBuster"), ("gameguard", "nProtect GameGuard"),
        ("xigncode", "XIGNCODE3"), ("anticheatexpert", "ACE"), ("ace-base", "ACE"), ("mhyprot", "mhyprot"),
    ];

    public GameFolderInfo Analyze(string installDirectory, string? preferredExecutable, string gameName)
    {
        var root = Path.GetFullPath(installDirectory);
        var exes = Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "*.exe", ExeSearch).Take(MaxExecutables).Select(f => new FileInfo(f)).ToList()
            : [];

        var antiCheats = DetectAntiCheats(root, exes);

        var helpers = exes
            .Where(f => GameExecutableClassifier.IsTelemetryHelper(f.Name) && !guard.IsProtectedProcess(f.FullName))
            .Select(f => f.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var main = preferredExecutable is not null && File.Exists(preferredExecutable)
            ? Path.GetFullPath(preferredExecutable)
            : PickMainExecutable(root, exes, gameName);

        var engine = DetectEngine(root, exes, main);
        var config = engine == GameEngine.Unreal ? FindUnrealConfigDirectory(main) : null;

        return new GameFolderInfo(main, engine, config, helpers, antiCheats);
    }

    internal string? PickMainExecutable(string root, IReadOnlyList<FileInfo> exes, string gameName)
    {
        var nameKey = Letters(gameName);
        var dirKey = Letters(new DirectoryInfo(root).Name);

        return exes
            .Where(f => !GameExecutableClassifier.IsNonGame(f.Name) && !guard.IsProtectedProcess(f.FullName))
            .Select(f => (File: f, Score: Score(f)))
            .OrderByDescending(x => x.Score)
            .Select(x => x.File.FullName)
            .FirstOrDefault();

        double Score(FileInfo f)
        {
            double score = Math.Min(f.Length / (1024.0 * 1024.0), 500);             // büyük exe → muhtemelen oyun
            var depth = Path.GetRelativePath(root, f.FullName).Count(c => c == '\\');
            score -= depth * 15;
            if (GameExecutableClassifier.IsUnrealShipping(f.Name)) score += 1000;    // UE paketlenmiş oyun
            if (Directory.Exists(Path.Combine(f.DirectoryName!, Path.GetFileNameWithoutExtension(f.Name) + "_Data")))
                score += 800;                                                        // Unity: Oyun.exe + Oyun_Data
            var exeKey = Letters(Path.GetFileNameWithoutExtension(f.Name));
            if (exeKey.Length >= 3 && (nameKey.Contains(exeKey) || exeKey.Contains(dirKey) || dirKey.Contains(exeKey)))
                score += 150;
            return score;
        }
    }

    private static GameEngine DetectEngine(string root, IReadOnlyList<FileInfo> exes, string? main)
    {
        if (exes.Any(f => GameExecutableClassifier.IsUnrealShipping(f.Name)) ||
            Directory.Exists(Path.Combine(root, "Engine", "Binaries")))
            return GameEngine.Unreal;

        if (main is not null)
        {
            var dir = Path.GetDirectoryName(main)!;
            if (File.Exists(Path.Combine(dir, "UnityPlayer.dll")) ||
                Directory.Exists(Path.Combine(dir, Path.GetFileNameWithoutExtension(main) + "_Data")))
                return GameEngine.Unity;
        }
        return File.Exists(Path.Combine(root, "UnityPlayer.dll")) ? GameEngine.Unity : GameEngine.Unknown;
    }

    private static List<string> DetectAntiCheats(string root, IReadOnlyList<FileInfo> exes)
    {
        var names = new List<string>();
        try
        {
            names.AddRange(Directory.EnumerateDirectories(root, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                MaxRecursionDepth = 2,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            }).Select(d => Path.GetFileName(d)));
        }
        catch (IOException) { /* klasör kaybolmuş olabilir */ }
        names.AddRange(exes.Select(e => e.Name));

        return AntiCheatMarkers
            .Where(m => names.Any(n => n.Contains(m.Fragment, StringComparison.OrdinalIgnoreCase)) ||
                        (m.Fragment == "battleye" && names.Any(n => Path.GetFileNameWithoutExtension(n)
                            .EndsWith("_BE", StringComparison.OrdinalIgnoreCase))))
            .Select(m => m.Label)
            .Distinct()
            .ToList();
    }

    /// <summary>
    /// Unreal: Proje\Binaries\Win64\Proje-Win64-Shipping.exe → %LOCALAPPDATA%\Proje\Saved\Config\Windows (veya
    /// WindowsNoEditor / WinGDK), yoksa Belgeler\My Games\Proje\Saved\Config\...
    /// </summary>
    internal static string? FindUnrealConfigDirectory(string? mainExecutable)
    {
        if (mainExecutable is null) return null;
        var binDir = new DirectoryInfo(Path.GetDirectoryName(mainExecutable)!);       // ...\Proje\Binaries\Win64
        var project = binDir.Parent?.Name.Equals("Binaries", StringComparison.OrdinalIgnoreCase) == true
            ? binDir.Parent.Parent?.Name
            : null;
        if (string.IsNullOrEmpty(project)) return null;

        string[] bases =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), project, "Saved", "Config"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games", project, "Saved", "Config"),
        ];
        string[] platforms = ["Windows", "WindowsNoEditor", "WinGDK"];

        // 1) Platform klasörü (en kesin), 2) Saved\Config, 3) Saved — oyun yapılandırmayı henüz oluşturmamış olabilir;
        //    yamalayıcı bu kök altında Engine.ini'yi özyinelemeli arar ve yalnızca VAR OLAN dosyalara dokunur.
        return bases.SelectMany(b => platforms.Select(p => Path.Combine(b, p))).FirstOrDefault(Directory.Exists)
               ?? bases.FirstOrDefault(Directory.Exists)
               ?? bases.Select(b => Path.GetDirectoryName(b)!).FirstOrDefault(Directory.Exists);
    }

    private static string Letters(string s) =>
        new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
