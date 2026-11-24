using System.Diagnostics;
using System.Globalization;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Models;

namespace GameOptimizer.Infrastructure.Processes;

/// <summary>
/// Yalnızca Process API'si ile çalışır: kapatma, öncelik ve affinity. Bellek okuma/yazma, enjeksiyon veya
/// hook YOKTUR. Anti-cheat ve kritik sistem süreçleri <see cref="IAntiCheatGuard"/> tarafından reddedilir.
/// </summary>
public sealed class ProcessTweaker(IStateBackupManager backup, IAntiCheatGuard guard, IAppLogger log)
    : IProcessTweaker, IStateRestorer
{
    private static readonly TimeSpan GracefulCloseTimeout = TimeSpan.FromSeconds(4);

    public bool CanRestore(BackupKind kind) => kind is BackupKind.TerminatedProcess or BackupKind.ProcessTuning;

    public IReadOnlyList<RunningProcessInfo> FindProcesses(string processName) => ProcessInspector.FindByName(processName);

    // ------------------------------------------------------------ arka plan uygulamaları

    public async Task<IReadOnlyList<TweakResult>> CloseBackgroundProcessesAsync(Guid sessionId, IEnumerable<string> processNames,
        bool relaunchLater, CancellationToken ct)
    {
        var results = new List<TweakResult>();
        foreach (var raw in processNames.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var name = raw.Trim();
            if (guard.IsProtectedProcess(name) || guard.IsCriticalSystemProcess(name))
            {
                results.Add(TweakResult.Blocked(name, "Anti-cheat veya kritik sistem süreci — dokunulmaz"));
                continue;
            }

            var running = ProcessInspector.FindByName(name);
            if (running.Count == 0)
            {
                results.Add(TweakResult.Skipped(name, "Çalışmıyor"));
                continue;
            }

            // Aynı uygulamanın birden çok örneği olabilir (Discord, Teams...). Yeniden başlatma için tek kayıt yeterli.
            var path = running.Select(r => r.ImagePath).FirstOrDefault(p => p is not null);
            if (path is not null && guard.IsProtectedPath(path))
            {
                results.Add(TweakResult.Blocked(name, $"Korumalı konum: {path}"));
                continue;
            }

            var entry = await backup.RecordAsync(sessionId, BackupKind.TerminatedProcess, path ?? name,
                new Dictionary<string, string>
                {
                    ["name"] = name,
                    ["path"] = path ?? "",
                    ["relaunch"] = (relaunchLater && path is not null).ToString(),
                }, ct: ct).ConfigureAwait(false);

            var closed = 0;
            foreach (var info in running)
            {
                if (await CloseProcessAsync(info.ProcessId, ct).ConfigureAwait(false)) closed++;
            }

            if (entry is not null) await backup.MarkAppliedAsync(entry.Id, ct: ct).ConfigureAwait(false);
            results.Add(closed > 0
                ? TweakResult.Applied(name, $"{closed}/{running.Count} örnek kapatıldı")
                : TweakResult.Failed(name, "Kapatılamadı"));
        }
        return results;
    }

    private async Task<bool> CloseProcessAsync(int pid, CancellationToken ct)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            // Önce nazik kapatma (WM_CLOSE): uygulama verisini kaydedebilsin.
            if (p.CloseMainWindow())
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(GracefulCloseTimeout);
                try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* zorla kapatmaya geç */ }
            }
            if (!p.HasExited) p.Kill(entireProcessTree: false);
            return true;
        }
        catch (ArgumentException)
        {
            return true; // zaten kapanmış
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            log.Warn($"PID {pid} kapatılamadı.", ex);
            return false;
        }
    }

    // ------------------------------------------------------------ yardımcı (crash reporter) süreçler

    public async Task<TweakResult> ApplyHelperPolicyAsync(Guid sessionId, RunningProcessInfo process, HelperProcessPolicy policy,
        CancellationToken ct)
    {
        var label = $"{process.Name} (PID {process.ProcessId})";
        if (guard.IsProtectedProcess(process.Name) || (process.ImagePath is not null && guard.IsProtectedProcess(process.ImagePath)))
            return TweakResult.Blocked(label, "Anti-cheat bileşeni — dokunulmaz");
        if (guard.IsCriticalSystemProcess(process.Name))
            return TweakResult.Blocked(label, "Kritik sistem süreci");

        switch (policy)
        {
            case HelperProcessPolicy.MonitorOnly:
                log.Info($"Yardımcı süreç algılandı (yalnızca izleme): {label} — {process.ImagePath}");
                return TweakResult.Skipped(label, "Yalnızca izleniyor");

            case HelperProcessPolicy.Terminate:
            {
                var entry = await backup.RecordAsync(sessionId, BackupKind.TerminatedProcess, $"pid:{process.ProcessId}",
                    new Dictionary<string, string> { ["name"] = process.Name, ["path"] = process.ImagePath ?? "", ["relaunch"] = "False" },
                    ct: ct).ConfigureAwait(false);
                var ok = await CloseProcessAsync(process.ProcessId, ct).ConfigureAwait(false);
                if (entry is not null)
                {
                    if (ok) await backup.MarkAppliedAsync(entry.Id, ct: ct).ConfigureAwait(false);
                    else await backup.MarkFailedAsync(entry.Id, "Sonlandırılamadı", ct).ConfigureAwait(false);
                }
                return ok ? TweakResult.Applied(label, "Sonlandırıldı") : TweakResult.Failed(label, "Sonlandırılamadı");
            }

            case HelperProcessPolicy.LowerPriority:
                return await SetPriorityAsync(sessionId, process.ProcessId, label, ProcessPriorityClass.Idle, null, ct).ConfigureAwait(false);

            default:
                return TweakResult.Skipped(label, "Bilinmeyen politika");
        }
    }

    // ------------------------------------------------------------ oyun süreci (gelişmiş)

    public Task<TweakResult> TuneGameProcessAsync(Guid sessionId, int processId, bool highPriority, AffinityMode affinity,
        long customMask, CancellationToken ct)
    {
        long? mask = affinity switch
        {
            AffinityMode.ExcludeCore0 when Environment.ProcessorCount > 1 => AllCoresMask() & ~1L,
            AffinityMode.Custom when (customMask & AllCoresMask()) != 0 => customMask & AllCoresMask(),
            _ => null,
        };
        var priority = highPriority ? ProcessPriorityClass.High : (ProcessPriorityClass?)null;
        if (priority is null && mask is null)
            return Task.FromResult(TweakResult.Skipped($"PID {processId}", "Öncelik/affinity değişikliği seçilmedi"));

        return SetPriorityAsync(sessionId, processId, $"Oyun PID {processId}", priority, mask, ct);
    }

    private async Task<TweakResult> SetPriorityAsync(Guid sessionId, int pid, string label, ProcessPriorityClass? priority,
        long? affinityMask, CancellationToken ct)
    {
        Process p;
        try { p = Process.GetProcessById(pid); }
        catch (ArgumentException) { return TweakResult.Skipped(label, "Süreç kapanmış"); }

        using (p)
        {
            BackupEntry? entry;
            try
            {
                entry = await backup.RecordAsync(sessionId, BackupKind.ProcessTuning, $"pid:{pid}",
                    new Dictionary<string, string>
                    {
                        ["pid"] = pid.ToString(CultureInfo.InvariantCulture),
                        ["name"] = p.ProcessName,
                        ["startTime"] = p.StartTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                        ["priority"] = p.PriorityClass.ToString(),
                        ["affinity"] = ((long)p.ProcessorAffinity).ToString(CultureInfo.InvariantCulture),
                    }, ct: ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // Korumalı süreçler PROCESS_QUERY_INFORMATION'ı reddedebilir — zorlamıyoruz.
                return TweakResult.Skipped(label, $"Süreç bilgisine erişim reddedildi ({ex.Message}); dokunulmadı");
            }

            try
            {
                if (priority is { } pr) p.PriorityClass = pr;
                if (affinityMask is { } m) p.ProcessorAffinity = ToNativeMask(m);
                if (entry is not null) await backup.MarkAppliedAsync(entry.Id, ct: ct).ConfigureAwait(false);
                return TweakResult.Applied(label,
                    $"{(priority is null ? "" : $"Öncelik={priority} ")}{(affinityMask is null ? "" : $"Affinity=0x{affinityMask:X}")}".Trim());
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                if (entry is not null) await backup.MarkFailedAsync(entry.Id, ex.Message, ct).ConfigureAwait(false);
                return TweakResult.Failed(label, ex.Message);
            }
        }
    }

    /// <summary>Tüm mantıksal çekirdekler. 32-bit süreçte maske 32 bit ile sınırlıdır (ProcessorAffinity = nint).</summary>
    private static long AllCoresMask()
    {
        var bits = Math.Min(Environment.ProcessorCount, IntPtr.Size * 8);
        return bits >= 64 ? -1L : (1L << bits) - 1;
    }

    /// <summary>
    /// Bit maskesini nint'e çevirir. 64-bit'te birebir; 32-bit'te maske zaten 32 bitle sınırlandığı için
    /// alt 32 bit işaretsiz olarak korunur (0xFFFFFFFF → -1). checked dönüşüm burada yanlışlıkla taşardı.
    /// </summary>
    internal static nint ToNativeMask(long mask) =>
        IntPtr.Size == 8 ? (nint)mask : (nint)unchecked((int)(uint)mask);

    // ------------------------------------------------------------ başlatma / geri alma

    /// <summary>Yalnızca bu launcher şemaları başlatılabilir (profiles.json'a yazılmış rastgele bir adres çalıştırılmaz).</summary>
    private static readonly HashSet<string> AllowedLaunchSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam", "com.epicgames.launcher", "uplay",
    };

    public void LaunchUnelevated(string target)
    {
        if (!IsAllowedLaunchTarget(target))
            throw new InvalidOperationException($"İzin verilmeyen başlatma hedefi: {target}");

        // Yükseltilmiş uygulamamızdan doğrudan Process.Start, oyunu da YÖNETİCİ olarak başlatırdı.
        // explorer.exe üzerinden başlatmak, süreci (veya launcher adresini) oturumdaki normal kullanıcı belirteciyle açar.
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        var psi = new ProcessStartInfo(explorer) { UseShellExecute = false };
        psi.ArgumentList.Add(target);
        Process.Start(psi)?.Dispose();
    }

    internal static bool IsAllowedLaunchTarget(string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return false;
        if (Uri.TryCreate(target, UriKind.Absolute, out var uri) && !uri.IsFile)
            return AllowedLaunchSchemes.Contains(uri.Scheme);
        return Path.IsPathRooted(target) &&
               string.Equals(Path.GetExtension(target), ".exe", StringComparison.OrdinalIgnoreCase) &&
               File.Exists(target);
    }

    public Task RestoreAsync(BackupEntry entry, CancellationToken ct)
    {
        switch (entry.Kind)
        {
            case BackupKind.TerminatedProcess:
                RestoreTerminated(entry);
                break;
            case BackupKind.ProcessTuning:
                RestoreTuning(entry);
                break;
        }
        return Task.CompletedTask;
    }

    private void RestoreTerminated(BackupEntry entry)
    {
        if (!bool.TryParse(entry.Get("relaunch"), out var relaunch) || !relaunch) return;
        var path = entry.Get("path");
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        if (ProcessInspector.FindByName(Path.GetFileName(path)).Count > 0) return; // kullanıcı zaten açmış
        if (guard.IsProtectedProcess(path) || guard.IsCriticalSystemProcess(path)) return;

        LaunchUnelevated(path);
        log.Info($"Arka plan uygulaması yeniden başlatıldı: {path}");
    }

    private void RestoreTuning(BackupEntry entry)
    {
        if (!int.TryParse(entry.Get("pid"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)) return;
        try
        {
            using var p = Process.GetProcessById(pid);
            // PID yeniden kullanımına karşı başlangıç zamanını doğrula.
            if (entry.Get("startTime") is { } st && p.StartTime.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) != st) return;
            if (Enum.TryParse<ProcessPriorityClass>(entry.Get("priority"), out var pr)) p.PriorityClass = pr;
            if (long.TryParse(entry.Get("affinity"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var aff) && aff != 0)
                p.ProcessorAffinity = ToNativeMask(aff);
        }
        catch (ArgumentException)
        {
            // Süreç kapanmış: geri alınacak bir şey yok.
        }
    }
}
