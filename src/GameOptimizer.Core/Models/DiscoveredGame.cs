namespace GameOptimizer.Core.Models;

public enum GameLauncher
{
    Steam,
    Epic,
    Gog,
    Ubisoft,
    Manual,
}

public enum GameEngine
{
    Unknown,
    Unreal,
    Unity,
}

/// <summary>Sistem taramasında bulunan, kurulu bir oyun.</summary>
public sealed record DiscoveredGame(
    string SourceId,
    string Name,
    GameLauncher Launcher,
    string InstallDirectory,
    string? ExecutablePath,
    string? LaunchUri,
    GameEngine Engine,
    string? ConfigDirectory,
    IReadOnlyList<string> HelperProcesses,
    IReadOnlyList<string> AntiCheats)
{
    public bool HasAntiCheat => AntiCheats.Count > 0;
    public bool CanLaunch => LaunchUri is not null || ExecutablePath is not null;
}

/// <summary>Bulunan oyundan, güvenli varsayılanlarla oyun profili üretir.</summary>
public static class GameProfileFactory
{
    public static GameProfile Create(DiscoveredGame game)
    {
        var profile = new GameProfile { Id = Guid.NewGuid() };
        Update(profile, game);
        // Standart katman: güvenli varsayılanlar.
        profile.StopTelemetryServices = true;
        profile.DisableCeipTasks = true;
        profile.HelperPolicy = HelperProcessPolicy.LowerPriority;
        profile.AutoApply = true;
        // Gelişmiş katman: yalnızca Gelişmiş Mod açıkken uygulanır (OptimizationEngine çift kapısı).
        profile.Advanced.PatchConfigTelemetryFlags = game.Engine == GameEngine.Unreal && game.ConfigDirectory is not null;
        profile.Advanced.RuleSetIds = ["unreal-engine"];
        // Anti-cheat'li (genelde online) oyunlarda ağ engelleme bağlantı sorununa yol açabilir: varsayılan kapalı.
        profile.Advanced.BlockAnalyticsDomains = false;
        return profile;
    }

    /// <summary>Tarama sonucunu mevcut profile işler; kullanıcının elle girdiği değerleri ezmez.</summary>
    public static void Update(GameProfile profile, DiscoveredGame game)
    {
        profile.SourceId = game.SourceId;
        if (string.IsNullOrWhiteSpace(profile.Name) || profile.Name == "Yeni Oyun") profile.Name = game.Name;
        if (string.IsNullOrWhiteSpace(profile.ExecutablePath) && game.ExecutablePath is not null) profile.ExecutablePath = game.ExecutablePath;
        profile.InstallDirectory ??= game.InstallDirectory;
        profile.ConfigDirectory ??= game.ConfigDirectory;
        profile.LaunchUri ??= game.LaunchUri;
        profile.MatchByInstallDirectory = true;
        foreach (var helper in game.HelperProcesses)
            if (!profile.HelperProcessNames.Contains(helper, StringComparer.OrdinalIgnoreCase))
                profile.HelperProcessNames.Add(helper);
    }
}
