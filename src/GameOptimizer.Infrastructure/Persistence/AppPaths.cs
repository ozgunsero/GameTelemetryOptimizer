namespace GameOptimizer.Infrastructure.Persistence;

/// <summary>
/// Uygulamanın tüm yerel dosyaları. Varsayılan kök %ProgramData%\GameTelemetryOptimizer —
/// sistem genelindeki değişiklikler (servis, hosts) kullanıcıdan bağımsız olduğu için yedek de makine düzeyindedir.
/// </summary>
public sealed class AppPaths
{
    public AppPaths(string? root = null)
    {
        Root = root ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "GameTelemetryOptimizer");
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(BackupFilesDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(RulesDirectory);
    }

    public string Root { get; }
    public string BackupStateFile => Path.Combine(Root, "backup_state.json");
    public string BackupFilesDirectory => Path.Combine(Root, "backups");
    public string SettingsFile => Path.Combine(Root, "settings.json");
    public string ProfilesFile => Path.Combine(Root, "profiles.json");
    public string RulesDirectory => Path.Combine(Root, "rules");
    public string RulesFile => Path.Combine(RulesDirectory, "telemetry_rules.json");
    public string LogsDirectory => Path.Combine(Root, "logs");
}
