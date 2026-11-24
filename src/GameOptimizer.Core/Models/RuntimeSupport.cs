namespace GameOptimizer.Core.Models;

public enum RuntimeSupportStatus
{
    Supported,
    /// <summary>Destek bitişine 90 günden az kaldı.</summary>
    EndingSoon,
    EndOfSupport,
    /// <summary>Tabloda olmayan (daha yeni) bir ana sürüm.</summary>
    Unknown,
}

public sealed record RuntimeSupportInfo(
    Version RuntimeVersion,
    string FrameworkDescription,
    string Channel,
    DateOnly? EndOfSupport,
    RuntimeSupportStatus Status)
{
    public override string ToString() => Status switch
    {
        RuntimeSupportStatus.Unknown => $"{FrameworkDescription} (destek tarihi bilinmiyor)",
        _ => $"{FrameworkDescription} ({Channel}, destek sonu {EndOfSupport:dd.MM.yyyy}" +
             (Status == RuntimeSupportStatus.EndOfSupport ? " — DESTEK BİTTİ)" : ")"),
    };
}

/// <summary>
/// Microsoft .NET yaşam döngüsü tablosu (kaynak: dotnet.microsoft.com/platform/support/policy/dotnet-core).
/// Uygulama yalnızca desteklenen sürümleri hedefler; bu tablo, roll-forward ile beklenmedik bir runtime'da
/// çalışıldığında kullanıcıyı uyarmak içindir.
/// </summary>
public static class RuntimeSupport
{
    private static readonly Dictionary<int, (string Channel, DateOnly End)> Lifecycle = new()
    {
        [8] = ("LTS", new DateOnly(2026, 11, 10)),
        [9] = ("STS", new DateOnly(2026, 11, 10)),
        [10] = ("LTS", new DateOnly(2028, 11, 14)),
        [11] = ("STS", new DateOnly(2028, 11, 14)),
    };

    public static RuntimeSupportInfo Evaluate(Version runtimeVersion, string frameworkDescription, DateOnly today)
    {
        if (!Lifecycle.TryGetValue(runtimeVersion.Major, out var info))
            return new RuntimeSupportInfo(runtimeVersion, frameworkDescription, "?", null, RuntimeSupportStatus.Unknown);

        var status = today > info.End ? RuntimeSupportStatus.EndOfSupport
            : today.AddDays(90) > info.End ? RuntimeSupportStatus.EndingSoon
            : RuntimeSupportStatus.Supported;
        return new RuntimeSupportInfo(runtimeVersion, frameworkDescription, info.Channel, info.End, status);
    }

    public static RuntimeSupportInfo Current() =>
        Evaluate(Environment.Version, System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            DateOnly.FromDateTime(DateTime.Today));
}
