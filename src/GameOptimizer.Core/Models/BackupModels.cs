namespace GameOptimizer.Core.Models;

/// <summary>
/// Tek bir sistem değişikliğinin orijinal durumu. Değişiklik uygulanmadan ÖNCE diske yazılır
/// (write-ahead), böylece uygulama çökse bile geri alma bilgisi kaybolmaz.
/// </summary>
public sealed class BackupEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid SessionId { get; init; }
    public BackupKind Kind { get; init; }

    /// <summary>Hedef (servis adı, görev yolu, dosya yolu, kural adı...).</summary>
    public string Target { get; init; } = "";

    /// <summary>
    /// Çakışma anahtarı. Aynı anahtar için geri alınmamış bir kayıt varsa yeni orijinal durum
    /// ALINMAZ — böylece zaten değiştirilmiş bir durum asla "orijinal" diye yedeklenmez.
    /// </summary>
    public string Key { get; init; } = "";

    public Dictionary<string, string> OriginalState { get; init; } = new();

    /// <summary>Uygulama sonrası bilgiler (ör. yamalanmış dosya özeti, oluşturulan güç planı GUID'i).</summary>
    public Dictionary<string, string> AppliedState { get; set; } = new();

    public string? BackupFilePath { get; set; }
    public string? BackupSha256 { get; set; }

    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
    public DateTimeOffset? RestoredAt { get; set; }
    public BackupStatus Status { get; set; } = BackupStatus.Pending;
    public string? LastError { get; set; }

    public string? Get(string key) => OriginalState.TryGetValue(key, out var v) ? v : null;
    public string? GetApplied(string key) => AppliedState.TryGetValue(key, out var v) ? v : null;
}

public sealed class BackupSession
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public SessionKind Kind { get; init; }
    public string Label { get; init; } = "";
    public Guid? ProfileId { get; init; }
    public OptimizationMode Mode { get; init; }
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.Now;
    public DateTimeOffset? EndedAt { get; set; }
    public List<BackupEntry> Entries { get; init; } = [];

    public bool HasPendingRestore => Entries.Any(e => BackupKinds.NeedsRestore(e.Status));
}

/// <summary>backup_state.json kök belgesi.</summary>
public sealed class BackupState
{
    public int SchemaVersion { get; set; } = 1;
    public List<BackupSession> Sessions { get; set; } = [];
}

public sealed class RestoreReport
{
    public int Restored { get; set; }
    public int Failed { get; set; }
    public List<string> Messages { get; } = [];

    public bool Success => Failed == 0;

    public void Merge(RestoreReport other)
    {
        Restored += other.Restored;
        Failed += other.Failed;
        Messages.AddRange(other.Messages);
    }

    public override string ToString() =>
        $"{Restored} değişiklik geri alındı, {Failed} hata." +
        (Messages.Count > 0 ? Environment.NewLine + string.Join(Environment.NewLine, Messages) : "");
}
