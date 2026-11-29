namespace GameOptimizer.Core.Models;

public enum ArtworkSource
{
    /// <summary>Kullanıcının elle seçtiği görsel.</summary>
    Custom,
    /// <summary>Steam'in yerel kütüphane önbelleği (appcache\librarycache).</summary>
    SteamLibraryCache,
    /// <summary>Görsel bulunamadı; oyunun exe ikonu kullanılır.</summary>
    ExecutableIcon,
    None,
}

/// <summary>Bir oyun için bulunan yerel görsel dosyaları (yalnızca yollar; okuma/çözme sunum katmanında yapılır).</summary>
public sealed record GameArtwork(
    ArtworkSource Source,
    string? ThumbnailPath,
    string? HeroPath,
    string? LogoPath,
    string? IconExecutablePath)
{
    public static GameArtwork None { get; } = new(ArtworkSource.None, null, null, null, null);
}
