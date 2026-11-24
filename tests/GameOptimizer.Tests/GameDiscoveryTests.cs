using GameOptimizer.Core.Catalog;
using GameOptimizer.Core.Models;
using GameOptimizer.Core.Security;
using GameOptimizer.Infrastructure.Discovery;
using GameOptimizer.Infrastructure.Processes;
using Xunit.Abstractions;

namespace GameOptimizer.Tests;

public class GameDiscoveryTests(ITestOutputHelper output)
{
    private static void MakeExe(string root, string relative, int sizeKb = 1)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[sizeKb * 1024]);
    }

    [Fact]
    public void Vdf_parser_reads_new_and_old_library_formats()
    {
        const string vdf = """
            "libraryfolders"
            {
                "0" { "path" "C:\\Program Files (x86)\\Steam" "apps" { "228980" "1" } }
                "1" { "path" "D:\\SteamLibrary" }
                "2" "E:\\OldStyleLibrary"
            }
            """;
        var root = KeyValuesParser.Parse(vdf)["libraryfolders"]!;
        Assert.Equal(@"C:\Program Files (x86)\Steam", root["0"]!.GetString("path"));
        Assert.Equal(@"D:\SteamLibrary", root["1"]!.GetString("path"));
        Assert.Equal(@"E:\OldStyleLibrary", root["2"]!.Value);
    }

    [Fact]
    public void Steam_source_reads_installed_manifests_and_skips_redistributables()
    {
        using var steam = new TempDir();
        var apps = Directory.CreateDirectory(Path.Combine(steam.Path, "steamapps")).FullName;
        Directory.CreateDirectory(Path.Combine(apps, "common", "StellarBlade"));
        Directory.CreateDirectory(Path.Combine(apps, "common", "Steamworks Shared"));
        Directory.CreateDirectory(Path.Combine(apps, "common", "Half"));
        File.WriteAllText(Path.Combine(apps, "appmanifest_3489700.acf"),
            "\"AppState\" { \"appid\" \"3489700\" \"name\" \"Stellar Blade™\" \"installdir\" \"StellarBlade\" \"StateFlags\" \"4\" }");
        File.WriteAllText(Path.Combine(apps, "appmanifest_228980.acf"),
            "\"AppState\" { \"appid\" \"228980\" \"name\" \"Steamworks Common Redistributables\" \"installdir\" \"Steamworks Shared\" \"StateFlags\" \"4\" }");
        File.WriteAllText(Path.Combine(apps, "appmanifest_1.acf"),
            "\"AppState\" { \"appid\" \"1\" \"name\" \"Yarım İndirme\" \"installdir\" \"Half\" \"StateFlags\" \"1026\" }");

        var entries = new SteamSource(new NullLogger(), steam.Path).Enumerate().ToList();

        var game = Assert.Single(entries);
        Assert.Equal("steam:3489700", game.SourceId);
        Assert.Equal("Stellar Blade™", game.Name);
        Assert.Equal("steam://rungameid/3489700", game.LaunchUri);
    }

    [Fact]
    public void Unreal_game_layout_is_analyzed_like_stellar_blade()
    {
        using var game = new TempDir();
        MakeExe(game.Path, @"SB\Binaries\Win64\SB-Win64-Shipping.exe", 300);
        MakeExe(game.Path, @"SB\Binaries\Win64\crs-handler.exe", 50);
        MakeExe(game.Path, @"SB\Binaries\Win64\crs-uploader.exe", 50);
        MakeExe(game.Path, @"Engine\Extras\Redist\en-us\UE4PrereqSetup_x64.exe", 500);
        MakeExe(game.Path, @"Engine\Binaries\Win64\UnrealCEFSubProcess.exe", 100);
        MakeExe(game.Path, "SB.exe", 10);

        var info = new GameFolderAnalyzer(new AntiCheatGuard()).Analyze(game.Path, null, "Stellar Blade");

        Assert.EndsWith(@"SB\Binaries\Win64\SB-Win64-Shipping.exe", info.MainExecutable);
        Assert.Equal(GameEngine.Unreal, info.Engine);
        Assert.Equal(["crs-handler.exe", "crs-uploader.exe"], info.HelperProcesses);
        Assert.Empty(info.AntiCheats);
    }

    [Fact]
    public void BattlEye_game_is_flagged_and_bootstrap_exe_is_not_picked()
    {
        using var game = new TempDir();
        MakeExe(game.Path, "GTA5_Enhanced.exe", 200);
        MakeExe(game.Path, "GTA5_Enhanced_BE.exe", 300);  // BattlEye başlatıcı, daha büyük olsa da seçilmemeli
        MakeExe(game.Path, "PlayGTAV.exe", 5);
        MakeExe(game.Path, @"BattlEye\BEService_x64.exe", 400);
        MakeExe(game.Path, @"Redistributables\Rockstar-Games-Launcher.exe", 900);

        var info = new GameFolderAnalyzer(new AntiCheatGuard()).Analyze(game.Path, null, "Grand Theft Auto V Enhanced");

        Assert.EndsWith("GTA5_Enhanced.exe", info.MainExecutable);
        Assert.Contains("BattlEye", info.AntiCheats);
    }

    [Fact]
    public void Launcher_and_reporters_are_not_picked_as_main_exe()
    {
        using var game = new TempDir();
        MakeExe(game.Path, @"NTEGlobal\NTEGlobalGame.exe", 100);
        MakeExe(game.Path, @"NTEGlobal\CrashClientReporter.exe", 200);
        MakeExe(game.Path, @"NTEGlobal\NTEGlobalErrRep.exe", 150);
        MakeExe(game.Path, @"NTEGlobal\NTEGlobalLauncher.exe", 120);
        MakeExe(game.Path, "NTEGlobalLauncher.exe", 120);

        var info = new GameFolderAnalyzer(new AntiCheatGuard()).Analyze(game.Path, null, "Neverness to Everness");

        Assert.EndsWith("NTEGlobalGame.exe", info.MainExecutable);
        Assert.Contains("CrashClientReporter.exe", info.HelperProcesses);
        Assert.Contains("NTEGlobalErrRep.exe", info.HelperProcesses);
    }

    [Theory]
    [InlineData("GTA5_Enhanced_BE.exe", true)]
    [InlineData("unins000.exe", true)]
    [InlineData("UE4PrereqSetup_x64.exe", true)]
    [InlineData("PES2021.exe", false)]
    [InlineData("RelicCardinal.exe", false)]
    public void Classifier_separates_game_from_tools(string file, bool nonGame) =>
        Assert.Equal(nonGame, GameExecutableClassifier.IsNonGame(file));

    [Theory]
    [InlineData("steam://rungameid/3489700", true)]
    [InlineData("com.epicgames.launcher://apps/a%3Ab%3Ac?action=launch", true)]
    [InlineData("uplay://launch/635/0", true)]
    [InlineData("https://example.com/x.exe", false)]
    [InlineData("ms-settings:privacy", false)]
    [InlineData(@"C:\Windows\System32\cmd.bat", false)]
    public void Only_whitelisted_launch_targets_are_allowed(string target, bool allowed) =>
        Assert.Equal(allowed, ProcessTweaker.IsAllowedLaunchTarget(target));

    [Fact]
    public void Profile_factory_uses_safe_defaults()
    {
        var game = new DiscoveredGame("steam:1", "Oyun", GameLauncher.Steam, @"D:\G", @"D:\G\Oyun.exe", "steam://rungameid/1",
            GameEngine.Unreal, @"C:\cfg", ["CrashReportClient.exe"], ["EasyAntiCheat"]);
        var p = GameProfileFactory.Create(game);

        Assert.True(p.MatchByInstallDirectory);
        Assert.Equal("steam://rungameid/1", p.LaunchUri);
        Assert.Contains("CrashReportClient.exe", p.HelperProcessNames);
        Assert.False(p.Advanced.BlockAnalyticsDomains);
        Assert.True(p.Advanced.PatchConfigTelemetryFlags); // yalnızca Gelişmiş Mod açıkken etkili
    }

    /// <summary>Bu makinedeki gerçek kütüphaneyi tarar ve sonucu yazdırır (salt-okunur).</summary>
    [Fact]
    [Trait("Category", "LocalMachine")]
    public async Task Scan_this_machine_prints_results()
    {
        var games = await new GameLibraryScanner(new AntiCheatGuard(), new NullLogger()).ScanAsync();
        foreach (var g in games)
        {
            output.WriteLine($"{g.Name} [{g.Launcher}/{g.Engine}] AC={string.Join("+", g.AntiCheats)}");
            output.WriteLine($"   exe : {g.ExecutablePath ?? "(bulunamadı)"}");
            output.WriteLine($"   uri : {g.LaunchUri}");
            output.WriteLine($"   cfg : {g.ConfigDirectory ?? "-"}   yardımcılar: {string.Join(", ", g.HelperProcesses)}");
        }
        Assert.All(games, g => Assert.True(Directory.Exists(g.InstallDirectory)));
    }
}
