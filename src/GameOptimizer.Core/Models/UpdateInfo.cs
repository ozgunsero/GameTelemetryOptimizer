namespace GameOptimizer.Core.Models;

/// <summary>GitHub'da bulunan, kurulabilir yeni sürüm.</summary>
public sealed record UpdateInfo(
    Version Version,
    string TagName,
    string? Notes,
    DateTimeOffset? PublishedAt,
    string ReleasePageUrl,
    string AssetName,
    Uri AssetUrl,
    long AssetSize,
    string Sha256);

public enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    Failed,
}

public sealed record UpdateCheckResult(UpdateCheckStatus Status, UpdateInfo? Update, string Message)
{
    public static UpdateCheckResult Fail(string message) => new(UpdateCheckStatus.Failed, null, message);
}
