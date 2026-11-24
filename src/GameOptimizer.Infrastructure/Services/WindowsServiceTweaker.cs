using System.ServiceProcess;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Models;
using Microsoft.Win32;

namespace GameOptimizer.Infrastructure.Services;

/// <summary>
/// Windows servislerini ServiceController (SCM) ile durdurur, başlangıç türünü resmi sc.exe aracıyla değiştirir.
/// (Registry'deki "Start" değerini doğrudan yazmak SCM önbelleğini güncellemediği için kullanılmaz.)
/// </summary>
public sealed class WindowsServiceTweaker(IStateBackupManager backup, IAntiCheatGuard guard, ICommandRunner cmd, IAppLogger log)
    : IServiceTweaker, IStateRestorer
{
    private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(30);

    public bool CanRestore(BackupKind kind) => kind == BackupKind.Service;

    public async Task<TweakResult> StopAndDisableAsync(Guid sessionId, string serviceName, CancellationToken ct)
    {
        if (guard.IsProtectedService(serviceName))
            return TweakResult.Blocked(serviceName, "Korumalı servis (anti-cheat / güvenlik / çekirdek sistem)");

        using var sc = TryOpen(serviceName);
        if (sc is null) return TweakResult.Skipped(serviceName, "Servis bu sistemde yok");

        var status = sc.Status;
        var startType = sc.StartType;
        var wasRunning = status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending;

        if (!wasRunning && startType == ServiceStartMode.Disabled)
            return TweakResult.Skipped(serviceName, "Zaten durdurulmuş ve devre dışı");

        var entry = await backup.RecordAsync(sessionId, BackupKind.Service, serviceName, new Dictionary<string, string>
        {
            ["status"] = status.ToString(),
            ["wasRunning"] = wasRunning.ToString(),
            ["startType"] = startType.ToString(),
            ["delayedAutoStart"] = ReadDelayedAutoStart(serviceName).ToString(),
        }, ct: ct).ConfigureAwait(false);

        if (entry is null) return TweakResult.AlreadyManaged(serviceName);

        try
        {
            // Önce devre dışı bırak: tetikleyici (trigger-start) ile oyun sırasında yeniden başlamasın.
            await SetStartTypeAsync(serviceName, ToScStartValue(ServiceStartMode.Disabled, false), ct).ConfigureAwait(false);

            if (wasRunning && sc.CanStop)
            {
                sc.Stop();
                await WaitForStatusAsync(sc, ServiceControllerStatus.Stopped, ct).ConfigureAwait(false);
            }

            await backup.MarkAppliedAsync(entry.Id, ct: ct).ConfigureAwait(false);
            return TweakResult.Applied(serviceName, wasRunning ? "Durduruldu ve devre dışı bırakıldı" : "Devre dışı bırakıldı");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await backup.MarkFailedAsync(entry.Id, ex.Message, ct).ConfigureAwait(false);
            log.Error($"Servis değiştirilemedi: {serviceName}", ex);
            return TweakResult.Failed(serviceName, ex.Message);
        }
    }

    public async Task RestoreAsync(BackupEntry entry, CancellationToken ct)
    {
        var name = entry.Target;
        using var sc = TryOpen(name);
        if (sc is null) return; // servis kaldırılmış

        if (Enum.TryParse<ServiceStartMode>(entry.Get("startType"), out var startType))
        {
            var delayed = bool.TryParse(entry.Get("delayedAutoStart"), out var d) && d; // okunamazsa: gecikmesiz
            await SetStartTypeAsync(name, ToScStartValue(startType, delayed), ct).ConfigureAwait(false);
        }

        if (bool.TryParse(entry.Get("wasRunning"), out var wasRunning) && wasRunning)
        {
            sc.Refresh();
            if (sc.Status is ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending)
            {
                if (sc.Status == ServiceControllerStatus.StopPending)
                    await WaitForStatusAsync(sc, ServiceControllerStatus.Stopped, ct).ConfigureAwait(false);
                sc.Start();
                await WaitForStatusAsync(sc, ServiceControllerStatus.Running, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task SetStartTypeAsync(string serviceName, string scValue, CancellationToken ct)
    {
        var r = await cmd.RunAsync("sc.exe", ["config", serviceName, "start=", scValue], ct: ct).ConfigureAwait(false);
        if (!r.Succeeded)
            throw new InvalidOperationException($"sc config başarısız (kod {r.ExitCode}).");
    }

    private static string ToScStartValue(ServiceStartMode mode, bool delayed) => mode switch
    {
        ServiceStartMode.Automatic when delayed => "delayed-auto",
        ServiceStartMode.Automatic => "auto",
        ServiceStartMode.Manual => "demand",
        ServiceStartMode.Disabled => "disabled",
        ServiceStartMode.Boot => "boot",
        ServiceStartMode.System => "system",
        _ => "demand",
    };

    private static bool ReadDelayedAutoStart(string serviceName)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}");
        return key?.GetValue("DelayedAutostart") is int v && v == 1;
    }

    private static ServiceController? TryOpen(string name)
    {
        var sc = new ServiceController(name);
        try
        {
            _ = sc.Status; // servis yoksa InvalidOperationException
            return sc;
        }
        catch (InvalidOperationException)
        {
            sc.Dispose();
            return null;
        }
    }

    private static Task WaitForStatusAsync(ServiceController sc, ServiceControllerStatus status, CancellationToken ct) =>
        Task.Run(() => sc.WaitForStatus(status, StatusTimeout), ct);
}
