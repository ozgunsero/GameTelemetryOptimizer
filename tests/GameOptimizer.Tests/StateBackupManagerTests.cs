using System.Text;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Catalog;
using GameOptimizer.Core.Models;
using GameOptimizer.Core.Security;
using GameOptimizer.Infrastructure.Backup;
using GameOptimizer.Infrastructure.Config;
using GameOptimizer.Infrastructure.Persistence;

namespace GameOptimizer.Tests;

public class StateBackupManagerTests
{
    private sealed class StaticRules : ITelemetryRuleRepository
    {
        public IReadOnlyList<TelemetryRuleSet> GetAll() => DefaultTelemetryRules.Create();
    }

    [Fact]
    public async Task Record_is_written_ahead_and_survives_reload()
    {
        using var root = new TempDir();
        var paths = new AppPaths(root.Path);
        var mgr = new StateBackupManager(paths, new NullLogger(), () => []);

        var session = await mgr.BeginSessionAsync(SessionKind.GameSession, "Test", null, OptimizationMode.Standard);
        await mgr.RecordAsync(session.Id, BackupKind.Service, "DiagTrack", new Dictionary<string, string> { ["wasRunning"] = "True" });

        // Yeni örnek = uygulama çöküp yeniden açıldı.
        var reloaded = new StateBackupManager(paths, new NullLogger(), () => []);
        var entry = Assert.Single(Assert.Single(reloaded.GetUnrestoredSessions()).Entries);
        Assert.Equal(BackupStatus.Pending, entry.Status);
        Assert.Equal("True", entry.Get("wasRunning"));
    }

    [Fact]
    public async Task Original_state_is_not_overwritten_by_a_second_session()
    {
        using var root = new TempDir();
        var mgr = new StateBackupManager(new AppPaths(root.Path), new NullLogger(), () => []);

        var s1 = await mgr.BeginSessionAsync(SessionKind.Manual, "Manuel", null, OptimizationMode.Standard);
        var first = await mgr.RecordAsync(s1.Id, BackupKind.Service, "DiagTrack", new Dictionary<string, string> { ["wasRunning"] = "True" });
        await mgr.MarkAppliedAsync(first!.Id);

        var s2 = await mgr.BeginSessionAsync(SessionKind.GameSession, "Oyun", null, OptimizationMode.Standard);
        var second = await mgr.RecordAsync(s2.Id, BackupKind.Service, "diagtrack", new Dictionary<string, string> { ["wasRunning"] = "False" });

        Assert.Null(second); // zaten değiştirilmiş durum "orijinal" diye kaydedilmez
    }

    [Fact]
    public async Task Restore_is_lifo_and_marks_session_closed()
    {
        using var root = new TempDir();
        var restorer = new RecordingRestorer(BackupKind.Service);
        var mgr = new StateBackupManager(new AppPaths(root.Path), new NullLogger(), () => [restorer]);

        var s = await mgr.BeginSessionAsync(SessionKind.GameSession, "Oyun", null, OptimizationMode.Standard);
        foreach (var name in new[] { "A", "B", "C" })
        {
            var e = await mgr.RecordAsync(s.Id, BackupKind.Service, name, new Dictionary<string, string>());
            await mgr.MarkAppliedAsync(e!.Id);
        }

        var report = await mgr.RestoreSessionAsync(s.Id);

        Assert.Equal(3, report.Restored);
        Assert.Equal(["C", "B", "A"], restorer.Restored);
        Assert.Empty(mgr.GetUnrestoredSessions());
    }

    [Fact]
    public async Task Missing_restorer_is_reported_as_failure_not_silently_dropped()
    {
        using var root = new TempDir();
        var mgr = new StateBackupManager(new AppPaths(root.Path), new NullLogger(), () => []);
        var s = await mgr.BeginSessionAsync(SessionKind.GameSession, "Oyun", null, OptimizationMode.Standard);
        await mgr.RecordAsync(s.Id, BackupKind.PowerPlan, "ActivePowerScheme", new Dictionary<string, string>());

        var report = await mgr.RestoreSessionAsync(s.Id);

        Assert.Equal(1, report.Failed);
        Assert.Single(mgr.GetUnrestoredSessions()); // tekrar denenebilsin diye açık kalır
    }

    [Fact]
    public async Task Config_patch_roundtrip_restores_exact_original_bytes()
    {
        using var root = new TempDir();
        using var game = new TempDir();
        var configDir = Directory.CreateDirectory(Path.Combine(game.Path, "Saved", "Config", "Windows")).FullName;
        var engineIni = Path.Combine(configDir, "Engine.ini");
        var original = "﻿[CrashReportClient]\r\nbAgreeToCrashUpload=true\r\n\r\n[Core.System]\r\nPaths=../../../Engine/Content\r\n";
        await File.WriteAllTextAsync(engineIni, original, new UTF8Encoding(false));
        var originalBytes = await File.ReadAllBytesAsync(engineIni);

        var log = new NullLogger();
        IStateRestorer? patcherRestorer = null;
        var mgr = new StateBackupManager(new AppPaths(root.Path), log, () => [patcherRestorer!]);
        var patcher = new ConfigTelemetryPatcher(mgr, new AntiCheatGuard(), new StaticRules(), log);
        patcherRestorer = patcher;

        var plan = patcher.BuildPlan(configDir, ["unreal-engine"]);
        Assert.Contains(plan.Changes, c => c.Key == "bAgreeToCrashUpload" && c.OldValue == "true");

        var session = await mgr.BeginSessionAsync(SessionKind.PersistentConfig, "Yama", null, OptimizationMode.Advanced);
        var results = await patcher.ApplyAsync(session.Id, plan, makeReadOnly: true, CancellationToken.None);
        Assert.All(results, r => Assert.Equal(TweakOutcome.Applied, r.Outcome));

        var patched = await File.ReadAllTextAsync(engineIni);
        Assert.Contains("bAgreeToCrashUpload=false", patched);
        Assert.Contains("bImplicitSend=false", patched);
        Assert.Contains("Paths=../../../Engine/Content", patched);
        Assert.True(File.GetAttributes(engineIni).HasFlag(FileAttributes.ReadOnly));

        // İkinci plan boş olmalı (idempotent).
        Assert.DoesNotContain(patcher.BuildPlan(configDir, ["unreal-engine"]).Changes, c => c.FilePath == engineIni);

        var report = await mgr.RestoreSessionAsync(session.Id);
        Assert.True(report.Success, report.ToString());
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(engineIni));
        Assert.False(File.GetAttributes(engineIni).HasFlag(FileAttributes.ReadOnly));
    }
}
