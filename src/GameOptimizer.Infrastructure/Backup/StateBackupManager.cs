using System.Globalization;
using System.Text.Json;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Models;
using GameOptimizer.Infrastructure.Persistence;

namespace GameOptimizer.Infrastructure.Backup;

/// <summary>
/// Dosya ve sistem durumu yedekleme / geri alma merkezi.
///
/// İlkeler:
/// 1. Write-ahead: Orijinal durum, değişiklik uygulanmadan ÖNCE backup_state.json'a atomik olarak yazılır.
/// 2. Tekil orijinal: Aynı anahtar için geri alınmamış kayıt varsa yeni "orijinal" alınmaz
///    (ör. zaten durdurulmuş DiagTrack, ikinci oturumda "orijinal: durdurulmuş" diye kaydedilmez).
/// 3. LIFO geri alma: Oturumlar ve kayıtlar ters sırada geri alınır.
/// 4. Dosya yedekleri SHA-256 ile doğrulanır; geri yüklemeden önce mevcut dosyanın da güvenlik kopyası alınır.
/// </summary>
public sealed class StateBackupManager : IStateBackupManager, IDisposable
{
    private readonly AppPaths _paths;
    private readonly IAppLogger _log;
    private readonly Func<IEnumerable<IStateRestorer>> _restorers;

    private readonly Lock _sync = new(); // .NET 9+ System.Threading.Lock: Monitor'dan daha hafif, amaca özel kilit
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private readonly SemaphoreSlim _restoreGate = new(1, 1);
    private BackupState _state;
    private long _version;
    private long _writtenVersion;

    public StateBackupManager(AppPaths paths, IAppLogger log, Func<IEnumerable<IStateRestorer>> restorers)
    {
        _paths = paths;
        _log = log;
        _restorers = restorers;
        _state = Load();
    }

    public string BackupRoot => _paths.BackupFilesDirectory;
    public event EventHandler? StateChanged;

    // ------------------------------------------------------------------ oturumlar

    public async Task<BackupSession> BeginSessionAsync(SessionKind kind, string label, Guid? profileId,
        OptimizationMode mode, CancellationToken ct = default)
    {
        var session = new BackupSession { Kind = kind, Label = label, ProfileId = profileId, Mode = mode };
        await MutateAsync(s => s.Sessions.Add(session), ct).ConfigureAwait(false);
        _log.Info($"Yedekleme oturumu başladı: {label} ({kind}, {mode})");
        return session;
    }

    public BackupSession? FindOpenSession(SessionKind kind, Guid? profileId)
    {
        lock (_sync)
        {
            return _state.Sessions.LastOrDefault(s => s.Kind == kind && s.ProfileId == profileId && s.EndedAt is null);
        }
    }

    public IReadOnlyList<BackupSession> GetSessions()
    {
        lock (_sync) return _state.Sessions.ToList();
    }

    public IReadOnlyList<BackupSession> GetUnrestoredSessions()
    {
        lock (_sync) return _state.Sessions.Where(s => s.HasPendingRestore).ToList();
    }

    // ------------------------------------------------------------------ kayıt

    public async Task<BackupEntry?> RecordAsync(Guid sessionId, BackupKind kind, string target,
        IReadOnlyDictionary<string, string> originalState, string? key = null, CancellationToken ct = default)
    {
        BackupEntry? created = null;
        var dedupKey = NormalizeKey(kind, key ?? target);

        await MutateAsync(s =>
        {
            if (FindActiveEntryLocked(s, kind, dedupKey) is not null) return;
            var session = FindSessionLocked(s, sessionId);
            created = new BackupEntry
            {
                SessionId = sessionId,
                Kind = kind,
                Target = target,
                Key = dedupKey,
                OriginalState = new Dictionary<string, string>(originalState),
            };
            session.Entries.Add(created);
        }, ct).ConfigureAwait(false);

        if (created is null) _log.Info($"{kind} '{target}': orijinal durum zaten yedekli, yeni kayıt alınmadı.");
        return created;
    }

    public async Task<BackupEntry?> BackupFileAsync(Guid sessionId, BackupKind kind, string filePath,
        IReadOnlyDictionary<string, string>? extraState = null, string? key = null, CancellationToken ct = default)
    {
        var fullPath = Path.GetFullPath(filePath);
        var dedupKey = NormalizeKey(kind, key ?? fullPath);

        lock (_sync)
        {
            if (FindActiveEntryLocked(_state, kind, dedupKey) is not null)
            {
                _log.Info($"'{fullPath}' için orijinal yedek zaten mevcut; yeniden yedeklenmeyecek.");
                return null;
            }
        }

        var info = new FileInfo(fullPath);
        if (!info.Exists) throw new FileNotFoundException("Yedeklenecek dosya bulunamadı.", fullPath);

        var entryId = Guid.NewGuid();
        var backupDir = Path.Combine(_paths.BackupFilesDirectory, entryId.ToString("N"));
        Directory.CreateDirectory(backupDir);
        var backupPath = Path.Combine(backupDir, FileUtil.SafeFileName(info.Name));

        var sourceHash = await FileUtil.Sha256Async(fullPath, ct).ConfigureAwait(false);
        File.Copy(fullPath, backupPath, overwrite: false);
        var copyHash = await FileUtil.Sha256Async(backupPath, ct).ConfigureAwait(false);
        if (!string.Equals(sourceHash, copyHash, StringComparison.Ordinal))
        {
            Directory.Delete(backupDir, recursive: true);
            throw new IOException($"Yedek doğrulaması başarısız (dosya kopyalama sırasında değişti): {fullPath}");
        }
        // Yedek kopyanın kendisi salt-okunur tutulur.
        File.SetAttributes(backupPath, FileAttributes.ReadOnly);

        var state = new Dictionary<string, string>
        {
            // Kalıcı veri: kültürden bağımsız yazılır/okunur.
            ["attributes"] = ((int)info.Attributes).ToString(CultureInfo.InvariantCulture),
            ["lastWriteTimeUtc"] = info.LastWriteTimeUtc.ToString("O", CultureInfo.InvariantCulture),
            ["length"] = info.Length.ToString(CultureInfo.InvariantCulture),
        };
        if (extraState is not null)
            foreach (var kv in extraState) state[kv.Key] = kv.Value;

        BackupEntry? created = null;
        await MutateAsync(s =>
        {
            if (FindActiveEntryLocked(s, kind, dedupKey) is not null) return; // yarış durumu
            created = new BackupEntry
            {
                Id = entryId,
                SessionId = sessionId,
                Kind = kind,
                Target = fullPath,
                Key = dedupKey,
                OriginalState = state,
                BackupFilePath = backupPath,
                BackupSha256 = sourceHash,
            };
            FindSessionLocked(s, sessionId).Entries.Add(created);
        }, ct).ConfigureAwait(false);

        if (created is null) TryDeleteDirectory(backupDir);
        else _log.Info($"Dosya yedeklendi: {fullPath} → {backupPath}");
        return created;
    }

    public Task MarkAppliedAsync(Guid entryId, IReadOnlyDictionary<string, string>? appliedState = null, CancellationToken ct = default) =>
        MutateAsync(s =>
        {
            var e = FindEntryLocked(s, entryId);
            if (e is null) return;
            e.Status = BackupStatus.Applied;
            e.LastError = null;
            if (appliedState is not null)
                foreach (var kv in appliedState) e.AppliedState[kv.Key] = kv.Value;
        }, ct);

    public Task MarkFailedAsync(Guid entryId, string error, CancellationToken ct = default) =>
        MutateAsync(s =>
        {
            var e = FindEntryLocked(s, entryId);
            if (e is null) return;
            e.Status = BackupStatus.ApplyFailed;
            e.LastError = error;
        }, ct);

    // ------------------------------------------------------------------ geri alma

    public async Task<RestoreReport> RestoreSessionAsync(Guid sessionId, Func<BackupEntry, bool>? filter = null,
        CancellationToken ct = default)
    {
        await _restoreGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await RestoreSessionCoreAsync(sessionId, filter, ct).ConfigureAwait(false);
        }
        finally
        {
            _restoreGate.Release();
        }
    }

    public async Task<RestoreReport> RestoreAllAsync(Func<BackupEntry, bool>? filter = null, CancellationToken ct = default)
    {
        await _restoreGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<Guid> sessionIds;
            lock (_sync)
            {
                sessionIds = _state.Sessions.Where(s => s.HasPendingRestore)
                    .OrderByDescending(s => s.StartedAt).Select(s => s.Id).ToList();
            }

            var total = new RestoreReport();
            foreach (var id in sessionIds)
                total.Merge(await RestoreSessionCoreAsync(id, filter, ct).ConfigureAwait(false));

            _log.Info($"Toplu geri alma tamamlandı: {total.Restored} başarılı, {total.Failed} hata.");
            return total;
        }
        finally
        {
            _restoreGate.Release();
        }
    }

    private async Task<RestoreReport> RestoreSessionCoreAsync(Guid sessionId, Func<BackupEntry, bool>? filter, CancellationToken ct)
    {
        var report = new RestoreReport();
        List<BackupEntry> entries;
        lock (_sync)
        {
            var session = _state.Sessions.FirstOrDefault(s => s.Id == sessionId);
            if (session is null) return report;
            entries = session.Entries
                .Where(e => BackupKinds.NeedsRestore(e.Status) && (filter?.Invoke(e) ?? true))
                .Reverse() // LIFO
                .ToList();
        }

        var restorers = _restorers().ToList();
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var restorer = restorers.FirstOrDefault(r => r.CanRestore(entry.Kind))
                               ?? throw new InvalidOperationException($"{entry.Kind} için geri yükleyici kayıtlı değil.");
                await restorer.RestoreAsync(entry, ct).ConfigureAwait(false);
                await SetRestoreStatusAsync(entry.Id, BackupStatus.Restored, null, ct).ConfigureAwait(false);
                report.Restored++;
                _log.Info($"Geri alındı: {entry.Kind} '{entry.Target}'");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await SetRestoreStatusAsync(entry.Id, BackupStatus.RestoreFailed, ex.Message, ct).ConfigureAwait(false);
                report.Failed++;
                report.Messages.Add($"{entry.Kind} '{entry.Target}': {ex.Message}");
                _log.Error($"Geri alma başarısız: {entry.Kind} '{entry.Target}'", ex);
            }
        }

        await MutateAsync(s =>
        {
            var session = s.Sessions.FirstOrDefault(x => x.Id == sessionId);
            if (session is not null && !session.HasPendingRestore) session.EndedAt ??= DateTimeOffset.Now;
        }, ct).ConfigureAwait(false);

        return report;
    }

    public async Task RestoreFileFromBackupAsync(BackupEntry entry, CancellationToken ct = default)
    {
        if (entry.BackupFilePath is null || !File.Exists(entry.BackupFilePath))
            throw new FileNotFoundException("Yedek dosyası bulunamadı.", entry.BackupFilePath);

        var backupHash = await FileUtil.Sha256Async(entry.BackupFilePath, ct).ConfigureAwait(false);
        if (!string.Equals(backupHash, entry.BackupSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Yedek dosyası bozulmuş (SHA-256 uyuşmuyor): {entry.BackupFilePath}");

        var target = entry.Target;
        var backupDir = Path.GetDirectoryName(entry.BackupFilePath)!;

        if (File.Exists(target))
        {
            var currentHash = await FileUtil.Sha256Async(target, ct).ConfigureAwait(false);
            if (string.Equals(currentHash, entry.BackupSha256, StringComparison.OrdinalIgnoreCase))
            {
                RestoreFileMetadata(entry, target);
                return; // zaten orijinal
            }

            // Kullanıcının oyun içinde yaptığı değişiklikler kaybolmasın diye mevcut hâlin güvenlik kopyası.
            var safety = Path.Combine(backupDir, $"pre-restore_{DateTime.Now:yyyyMMdd_HHmmss}_{Path.GetFileName(target)}");
            File.Copy(target, safety, overwrite: true);
            File.SetAttributes(target, File.GetAttributes(target) & ~FileAttributes.ReadOnly);
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        }

        File.Copy(entry.BackupFilePath, target, overwrite: true);
        RestoreFileMetadata(entry, target);
    }

    private static void RestoreFileMetadata(BackupEntry entry, string target)
    {
        if (entry.Get("lastWriteTimeUtc") is { } lw && DateTime.TryParse(lw, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var lwt))
        {
            File.SetAttributes(target, File.GetAttributes(target) & ~FileAttributes.ReadOnly);
            File.SetLastWriteTimeUtc(target, lwt);
        }
        if (entry.Get("attributes") is { } a && int.TryParse(a, NumberStyles.Integer, CultureInfo.InvariantCulture, out var attrs))
            File.SetAttributes(target, (FileAttributes)attrs);
    }

    public async Task PruneHistoryAsync(TimeSpan olderThan, CancellationToken ct = default)
    {
        var cutoff = DateTimeOffset.Now - olderThan;
        var removedDirs = new List<string>();
        await MutateAsync(s =>
        {
            // Geri alınmış eski oturumlar + hiç değişiklik içermeyen (her şey zaten ayarlıydı) eski oturumlar.
            var old = s.Sessions.Where(x => !x.HasPendingRestore &&
                                            ((x.EndedAt is { } end && end < cutoff) || (x.Entries.Count == 0 && x.StartedAt < cutoff)))
                .ToList();
            foreach (var session in old)
            {
                foreach (var e in session.Entries)
                    if (e.BackupFilePath is not null) removedDirs.Add(Path.GetDirectoryName(e.BackupFilePath)!);
                s.Sessions.Remove(session);
            }
        }, ct).ConfigureAwait(false);

        foreach (var dir in removedDirs) TryDeleteDirectory(dir);
    }

    // ------------------------------------------------------------------ iç yardımcılar

    private Task SetRestoreStatusAsync(Guid entryId, BackupStatus status, string? error, CancellationToken ct) =>
        MutateAsync(s =>
        {
            var e = FindEntryLocked(s, entryId);
            if (e is null) return;
            e.Status = status;
            e.LastError = error;
            if (status == BackupStatus.Restored) e.RestoredAt = DateTimeOffset.Now;
        }, ct);

    /// <summary>Bellek içi durumu kilit altında değiştirir ve diske atomik olarak yazar.</summary>
    private async Task MutateAsync(Action<BackupState> mutate, CancellationToken ct)
    {
        string json;
        long version;
        lock (_sync)
        {
            mutate(_state);
            version = ++_version;
            json = JsonSerializer.Serialize(_state, JsonDefaults.Options);
        }

        await _ioGate.WaitAsync(CancellationToken.None).ConfigureAwait(false); // yazım yarıda kesilmemeli
        try
        {
            if (version > _writtenVersion)
            {
                await FileUtil.WriteAllTextAtomicAsync(_paths.BackupStateFile, json, null, keepPreviousAsBak: true, CancellationToken.None)
                    .ConfigureAwait(false);
                _writtenVersion = version;
            }
        }
        finally
        {
            _ioGate.Release();
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private BackupState Load()
    {
        foreach (var candidate in new[] { _paths.BackupStateFile, _paths.BackupStateFile + ".bak" })
        {
            try
            {
                var loaded = FileUtil.ReadJson<BackupState>(candidate);
                if (loaded is not null) return loaded;
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                var corrupt = $"{candidate}.corrupt-{DateTime.Now:yyyyMMddHHmmss}";
                try { File.Copy(candidate, corrupt, overwrite: true); } catch { /* en iyi çaba */ }
                _log.Error($"Yedek durum dosyası okunamadı, kopyası saklandı: {corrupt}", ex);
            }
        }
        return new BackupState();
    }

    private static string NormalizeKey(BackupKind kind, string key) => $"{kind}:{key.Trim().ToUpperInvariant()}";

    private static BackupEntry? FindActiveEntryLocked(BackupState s, BackupKind kind, string key) =>
        s.Sessions.SelectMany(x => x.Entries)
            .FirstOrDefault(e => e.Kind == kind && e.Key == key && e.Status is BackupStatus.Pending or BackupStatus.Applied);

    private static BackupSession FindSessionLocked(BackupState s, Guid sessionId) =>
        s.Sessions.FirstOrDefault(x => x.Id == sessionId)
        ?? throw new InvalidOperationException($"Yedekleme oturumu bulunamadı: {sessionId}");

    private static BackupEntry? FindEntryLocked(BackupState s, Guid entryId) =>
        s.Sessions.SelectMany(x => x.Entries).FirstOrDefault(e => e.Id == entryId);

    public void Dispose()
    {
        _ioGate.Dispose();
        _restoreGate.Dispose();
    }

    private void TryDeleteDirectory(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex)
        {
            _log.Warn($"Yedek klasörü silinemedi: {dir}", ex);
        }
    }
}
