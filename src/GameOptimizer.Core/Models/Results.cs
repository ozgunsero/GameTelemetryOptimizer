namespace GameOptimizer.Core.Models;

public sealed record TweakResult(string Target, TweakOutcome Outcome, string Message)
{
    public static TweakResult Applied(string target, string message = "Uygulandı") => new(target, TweakOutcome.Applied, message);
    public static TweakResult Skipped(string target, string message) => new(target, TweakOutcome.Skipped, message);
    public static TweakResult AlreadyManaged(string target) =>
        new(target, TweakOutcome.AlreadyManaged, "Orijinal durum başka bir açık oturumda zaten yedekli");
    public static TweakResult Blocked(string target, string reason) => new(target, TweakOutcome.Blocked, reason);
    public static TweakResult Failed(string target, string error) => new(target, TweakOutcome.Failed, error);

    public override string ToString() => $"[{Outcome}] {Target}: {Message}";
}

public sealed class SessionReport(Guid sessionId, OptimizationMode mode)
{
    public Guid SessionId { get; } = sessionId;
    public OptimizationMode Mode { get; } = mode;
    public List<TweakResult> Results { get; } = [];

    public void Add(TweakResult r) => Results.Add(r);
    public void AddRange(IEnumerable<TweakResult> rs) => Results.AddRange(rs);

    public int AppliedCount => Results.Count(r => r.Outcome == TweakOutcome.Applied);
    public int FailedCount => Results.Count(r => r.Outcome == TweakOutcome.Failed);

    public override string ToString() =>
        $"Mod: {Mode}, uygulanan: {AppliedCount}, hata: {FailedCount}" + Environment.NewLine +
        string.Join(Environment.NewLine, Results);
}

public sealed record RunningProcessInfo(int ProcessId, string Name, string? ImagePath);

public sealed record LogEntry(DateTimeOffset Time, AppLogLevel Level, string Message)
{
    public override string ToString() => $"{Time:HH:mm:ss} [{Level}] {Message}";
}

public sealed record CommandResult(int ExitCode, string StdOut, string StdErr)
{
    public bool Succeeded => ExitCode == 0;
}
