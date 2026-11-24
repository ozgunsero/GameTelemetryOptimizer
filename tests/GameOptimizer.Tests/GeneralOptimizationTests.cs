using GameOptimizer.Application;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Models;
using GameOptimizer.Infrastructure.Backup;
using GameOptimizer.Infrastructure.Persistence;
using GameOptimizer.Infrastructure.SystemSettings;
using Microsoft.Win32;
using Hive = GameOptimizer.Core.Models.RegistryHive;

namespace GameOptimizer.Tests;

/// <summary>Kayıt Defteri testleri yalnızca HKCU altında geçici bir anahtar kullanır ve sonunda siler.</summary>
public sealed class RegistryTweakerTests : IDisposable
{
    private readonly string _keyPath = $@"Software\GameTelemetryOptimizerTests\{Guid.NewGuid():N}";
    private readonly TempDir _root = new();

    public void Dispose()
    {
        Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(_keyPath, throwOnMissingSubKey: false);
        Microsoft.Win32.Registry.CurrentUser.DeleteSubKey(@"Software\GameTelemetryOptimizerTests", throwOnMissingSubKey: false);
        _root.Dispose();
    }

    private (StateBackupManager Backup, RegistryTweaker Tweaker) Create(params RegistryTweak[] catalog)
    {
        RegistryTweaker? tweaker = null;
        var backup = new StateBackupManager(new AppPaths(_root.Path), new NullLogger(), () => [tweaker!]);
        tweaker = new RegistryTweaker(backup, new NullLogger(), catalog);
        return (backup, tweaker);
    }

    private RegistryTweak Tweak(string name, int value = 0) =>
        new("test." + name, RegistryTweakGroup.Privacy, Hive.CurrentUser, _keyPath, name, value, "Test " + name);

    [Fact]
    public async Task Missing_value_and_key_are_created_then_fully_removed_on_restore()
    {
        var t = Tweak("Enabled");
        var (backup, tweaker) = Create(t);
        var session = await backup.BeginSessionAsync(SessionKind.General, "t", null, OptimizationMode.Standard);

        var r = await tweaker.ApplyAsync(session.Id, t.Id, CancellationToken.None);
        Assert.Equal(TweakOutcome.Applied, r.Outcome);
        using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(_keyPath)) Assert.Equal(0, k!.GetValue("Enabled"));

        var report = await backup.RestoreSessionAsync(session.Id);
        Assert.True(report.Success, report.ToString());
        using var after = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(_keyPath);
        Assert.Null(after); // anahtarı biz oluşturduk ve boş kaldı → silindi
    }

    [Fact]
    public async Task Existing_value_of_other_type_is_restored_exactly()
    {
        using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(_keyPath))
        {
            k.SetValue("Mode", "orijinal-metin", RegistryValueKind.String);
            k.SetValue("Other", 42, RegistryValueKind.DWord);
        }
        var t = Tweak("Mode");
        var (backup, tweaker) = Create(t);
        var session = await backup.BeginSessionAsync(SessionKind.General, "t", null, OptimizationMode.Standard);

        Assert.Equal(TweakOutcome.Applied, (await tweaker.ApplyAsync(session.Id, t.Id, CancellationToken.None)).Outcome);
        await backup.RestoreSessionAsync(session.Id);

        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(_keyPath)!;
        Assert.Equal(RegistryValueKind.String, key.GetValueKind("Mode"));
        Assert.Equal("orijinal-metin", key.GetValue("Mode"));
        Assert.Equal(42, key.GetValue("Other")); // dokunulmayan değer yerinde
    }

    [Fact]
    public async Task Already_set_value_is_skipped_and_unknown_id_is_blocked()
    {
        using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(_keyPath)) k.SetValue("Done", 0, RegistryValueKind.DWord);
        var t = Tweak("Done");
        var (backup, tweaker) = Create(t);
        var session = await backup.BeginSessionAsync(SessionKind.General, "t", null, OptimizationMode.Standard);

        Assert.Equal(TweakOutcome.Skipped, (await tweaker.ApplyAsync(session.Id, t.Id, CancellationToken.None)).Outcome);
        Assert.Equal(TweakOutcome.Blocked, (await tweaker.ApplyAsync(session.Id, @"HKLM\SOFTWARE\Anything", CancellationToken.None)).Outcome);
    }

    [Fact]
    public void Built_in_catalog_only_uses_documented_privacy_and_gaming_keys()
    {
        Assert.All(Core.Catalog.KnownTargets.RegistryTweaks, t =>
        {
            Assert.DoesNotContain("..", t.KeyPath);
            Assert.True(t.KeyPath.StartsWith(@"Software\", StringComparison.OrdinalIgnoreCase) ||
                        t.KeyPath.StartsWith(@"SOFTWARE\Policies\", StringComparison.Ordinal) ||
                        t.KeyPath.StartsWith(@"System\GameConfigStore", StringComparison.Ordinal), t.FullPath);
        });
        Assert.Equal(Core.Catalog.KnownTargets.RegistryTweaks.Count,
            Core.Catalog.KnownTargets.RegistryTweaks.Select(t => t.Id).Distinct().Count());
    }
}

/// <summary>OptimizationEngine'in genel optimizasyon kuralları (sahte tweaker'larla, sisteme dokunmadan).</summary>
public sealed class GeneralOptimizationEngineTests : IDisposable
{
    private readonly TempDir _root = new();
    public void Dispose() => _root.Dispose();

    private sealed class Calls : IStateRestorer
    {
        public List<string> Applied { get; } = [];
        public List<string> Restored { get; } = [];
        public bool CanRestore(BackupKind kind) => true;
        public Task RestoreAsync(BackupEntry entry, CancellationToken ct) { Restored.Add(entry.Target); return Task.CompletedTask; }
    }

    private sealed class FakeSettings(bool advanced) : ISettingsStore
    {
        public AppSettings Current { get; } = new() { AdvancedModeEnabled = advanced };
        public Task SaveAsync(CancellationToken ct = default) => Task.CompletedTask;
        public event EventHandler? SettingsChanged { add { } remove { } }
    }

    /// <summary>Her çağrıyı kaydeder ve yedeğe bir kayıt yazar (geri alma kapsamını test edebilmek için).</summary>
    private sealed class Fake(IStateBackupManager backup, Calls calls) :
        IServiceTweaker, IScheduledTaskTweaker, IRegistryTweaker, IPowerPlanManager, IEtwSessionManager, INetworkBlocker,
        IProcessTweaker, IConfigTelemetryPatcher
    {
        private async Task<TweakResult> Do(Guid session, BackupKind kind, string target)
        {
            calls.Applied.Add(target);
            var e = await backup.RecordAsync(session, kind, target, new Dictionary<string, string>());
            if (e is not null) await backup.MarkAppliedAsync(e.Id);
            return TweakResult.Applied(target);
        }

        public Task<TweakResult> StopAndDisableAsync(Guid s, string n, CancellationToken ct) => Do(s, BackupKind.Service, "svc:" + n);
        public Task<TweakResult> DisableAsync(Guid s, string t, CancellationToken ct) => Do(s, BackupKind.ScheduledTask, "task:" + t);
        public Task<TweakResult> ApplyAsync(Guid s, string id, CancellationToken ct) => Do(s, BackupKind.Registry, "reg:" + id);
        public Task<TweakResult> SwitchToHighPerformanceAsync(Guid s, CancellationToken ct) => Do(s, BackupKind.PowerPlan, "power");
        public Task<TweakResult> StopSessionAsync(Guid s, string n, CancellationToken ct) => Do(s, BackupKind.EtwSession, "etw:" + n);
        public async Task<IReadOnlyList<TweakResult>> BlockAsync(Guid s, IReadOnlyList<string> d, NetworkBlockMethod m, CancellationToken ct) =>
            [await Do(s, BackupKind.HostsFile, "hosts")];
        public Task<RestoreReport> EmergencyUnblockAllAsync(CancellationToken ct) => Task.FromResult(new RestoreReport());
        public IReadOnlyList<RunningProcessInfo> FindProcesses(string n) => [];
        public async Task<IReadOnlyList<TweakResult>> CloseBackgroundProcessesAsync(Guid s, IEnumerable<string> n, bool r, CancellationToken ct) =>
            [await Do(s, BackupKind.TerminatedProcess, "close:" + string.Join(",", n))];
        public Task<TweakResult> ApplyHelperPolicyAsync(Guid s, RunningProcessInfo p, HelperProcessPolicy po, CancellationToken ct) =>
            Task.FromResult(TweakResult.Skipped("h", "h"));
        public Task<TweakResult> TuneGameProcessAsync(Guid s, int pid, bool h, AffinityMode a, long m, CancellationToken ct) =>
            Task.FromResult(TweakResult.Skipped("t", "t"));
        public void LaunchUnelevated(string target) { }
        public ConfigPatchPlan BuildPlan(string dir, IEnumerable<string> ids) => new([], []);
        public Task<IReadOnlyList<TweakResult>> ApplyAsync(Guid s, ConfigPatchPlan p, bool ro, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TweakResult>>([]);
    }

    private (OptimizationEngine Engine, StateBackupManager Backup, Calls Calls) Create(bool advanced)
    {
        var calls = new Calls();
        var backup = new StateBackupManager(new AppPaths(_root.Path), new NullLogger(), () => [calls]);
        var f = new Fake(backup, calls);
        var settings = new FakeSettings(advanced);
        settings.Current.ApprovedEtwSessions.Add("Diagtrack-Listener");
        settings.Current.ApprovedBlockDomains.Add("cdp.cloud.unity3d.com");
        var engine = new OptimizationEngine(backup, settings, f, f, f, f, f, f, f, f, new NullLogger());
        return (engine, backup, calls);
    }

    private static GeneralOptimizationOptions AllOptions() => new()
    {
        DisableGameDvr = true,
        CloseBackgroundApps = true,
        BackgroundApps = ["OneDrive.exe"],
        SwitchToHighPerformancePlan = true,
        StopEtwSessions = true,
        BlockAnalyticsDomains = true,
    };

    [Fact]
    public async Task Standard_mode_never_runs_advanced_options()
    {
        var (engine, _, calls) = Create(advanced: false);

        var report = await engine.ApplyGeneralOptimizationAsync(AllOptions());

        Assert.Contains("svc:DiagTrack", calls.Applied);
        Assert.Contains("reg:privacy.advertising-id", calls.Applied);
        Assert.Contains("reg:gaming.dvr-config", calls.Applied);
        Assert.Contains("close:OneDrive.exe", calls.Applied);
        Assert.DoesNotContain("power", calls.Applied);
        Assert.DoesNotContain(calls.Applied, c => c.StartsWith("etw:", StringComparison.Ordinal) || c == "hosts");
        Assert.Contains(report.Results, r => r.Target == "Gelişmiş katman" && r.Outcome == TweakOutcome.Skipped);
    }

    [Fact]
    public async Task Advanced_mode_runs_advanced_options()
    {
        var (engine, _, calls) = Create(advanced: true);
        await engine.ApplyGeneralOptimizationAsync(AllOptions());
        Assert.Contains("power", calls.Applied);
        Assert.Contains("etw:Diagtrack-Listener", calls.Applied);
        Assert.Contains("hosts", calls.Applied);
    }

    [Fact]
    public async Task Unchecked_groups_are_not_applied()
    {
        var (engine, _, calls) = Create(advanced: false);
        await engine.ApplyGeneralOptimizationAsync(new GeneralOptimizationOptions
        {
            StopTelemetryServices = false, DisableCeipTasks = false, ApplyPrivacySettings = false, EnableGameMode = true,
        });
        Assert.Equal(["reg:gaming.game-mode"], calls.Applied);
    }

    [Fact]
    public async Task Revert_restores_only_general_sessions_and_updates_status()
    {
        var (engine, backup, calls) = Create(advanced: false);
        var game = await backup.BeginSessionAsync(SessionKind.GameSession, "Oyun", Guid.NewGuid(), OptimizationMode.Standard);
        var gameEntry = await backup.RecordAsync(game.Id, BackupKind.PowerPlan, "oyun-oturumu-degisikligi", new Dictionary<string, string>());
        await backup.MarkAppliedAsync(gameEntry!.Id);

        await engine.ApplyGeneralOptimizationAsync(new GeneralOptimizationOptions());
        Assert.True(engine.GetGeneralOptimizationStatus().IsActive);

        var report = await engine.RevertGeneralOptimizationAsync();

        Assert.True(report.Success);
        Assert.DoesNotContain("oyun-oturumu-degisikligi", calls.Restored);
        Assert.Contains("svc:DiagTrack", calls.Restored);
        Assert.False(engine.GetGeneralOptimizationStatus().IsActive);
        Assert.Single(backup.GetUnrestoredSessions()); // oyun oturumu açık kaldı
    }
}
