using System.Diagnostics;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Catalog;
using GameOptimizer.Core.Models;

namespace GameOptimizer.Infrastructure.Processes;

/// <summary>
/// Oyun süreçlerini periyodik anlık görüntü ile izler ve PROFİL düzeyinde olay üretir:
///  - Profil için ilk eşleşen süreç → GameStarted (IsFirst = true),
///  - Sonraki her yeni eşleşme → GameStarted (IsFirst = false; IsPrimary asıl exe ise true),
///  - Profilin son süreci de kapanınca → GameExited.
///
/// Eşleşme: asıl exe yolu (birincil) veya MatchByInstallDirectory açıksa kurulum klasörü altındaki
/// herhangi bir oyun süreci (launcher, kurulum ve hata raporlayıcılar hariç).
/// Oyun sürecine handle AÇILMAZ; yalnızca exe yolu için PROCESS_QUERY_LIMITED_INFORMATION kullanılır ve
/// her PID için bir kez sorgulanıp önbelleğe alınır.
/// </summary>
public sealed class PollingProcessWatcher(IAppLogger log, IAntiCheatGuard guard) : IProcessWatcher
{
    private readonly Dictionary<int, string?> _pathCache = new();
    private readonly Dictionary<Guid, HashSet<int>> _running = new();
    private readonly Dictionary<Guid, GameProfile> _runningProfiles = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public event EventHandler<GameProcessEventArgs>? GameStarted;
    public event EventHandler<GameProcessEventArgs>? GameExited;

    public void Start(Func<IReadOnlyList<GameProfile>> profilesProvider, TimeSpan interval)
    {
        Stop();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loop = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(interval);
            do
            {
                try { Poll(profilesProvider()); }
                catch (Exception ex) { log.Error("Süreç izleme turu başarısız.", ex); }
            }
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }, token);
    }

    private void Poll(IReadOnlyList<GameProfile> profiles)
    {
        // Çalışırken listeden çıkarılan profiller de kapanışı görülene kadar izlenmeye devam eder.
        var matchers = profiles
            .Concat(_runningProfiles.Values.Where(r => profiles.All(p => p.Id != r.Id)))
            .Select(p => new Matcher(p, guard))
            .Where(m => m.IsValid)
            .ToList();

        var snapshot = new Dictionary<int, string>();
        foreach (var p in Process.GetProcesses())
        {
            using (p) snapshot[p.Id] = p.ProcessName;
        }
        foreach (var dead in _pathCache.Keys.Where(pid => !snapshot.ContainsKey(pid)).ToList()) _pathCache.Remove(dead);

        var anyDirectoryMatcher = matchers.Any(m => m.Root is not null);
        var exeNames = matchers.Where(m => m.ExeName is not null).Select(m => m.ExeName!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matches = matchers.ToDictionary(m => m.Profile.Id, _ => new List<(int Pid, bool Primary)>());

        foreach (var (pid, name) in snapshot)
        {
            if (pid <= 4) continue; // Idle / System
            if (!anyDirectoryMatcher && !exeNames.Contains(name)) continue;

            if (!_pathCache.TryGetValue(pid, out var path))
            {
                path = ProcessInspector.TryGetImagePath(pid);
                _pathCache[pid] = path;
            }
            if (path is null) continue;

            foreach (var m in matchers)
            {
                var kind = m.Match(path);
                if (kind != MatchKind.None) matches[m.Profile.Id].Add((pid, kind == MatchKind.Primary));
            }
        }

        foreach (var m in matchers)
        {
            var id = m.Profile.Id;
            var now = matches[id];
            var before = _running.TryGetValue(id, out var set) ? set : [];
            var first = before.Count == 0;

            // Birincil (asıl exe) önce bildirilsin.
            foreach (var (pid, primary) in now.Where(x => !before.Contains(x.Pid)).OrderByDescending(x => x.Primary))
            {
                log.Info($"Oyun süreci algılandı: {m.Profile.Name} (PID {pid}{(primary ? ", asıl exe" : "")})");
                GameStarted?.Invoke(this, new GameProcessEventArgs(m.Profile, pid, primary, first));
                first = false;
            }

            if (now.Count == 0)
            {
                if (before.Count > 0)
                {
                    log.Info($"Oyun kapandı: {m.Profile.Name}");
                    GameExited?.Invoke(this, new GameProcessEventArgs(m.Profile, before.First(), isFirst: false));
                }
                _running.Remove(id);
                _runningProfiles.Remove(id);
            }
            else
            {
                _running[id] = now.Select(x => x.Pid).ToHashSet();
                _runningProfiles[id] = m.Profile;
            }
        }
    }

    public void Stop()
    {
        _cts?.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch { /* iptal */ }
        _cts?.Dispose();
        _cts = null;
        _loop = null;
    }

    public void Dispose() => Stop();

    private enum MatchKind { None, Primary, Secondary }

    private sealed class Matcher
    {
        private readonly IAntiCheatGuard _guard;
        private readonly string? _exePath;

        public Matcher(GameProfile profile, IAntiCheatGuard guard)
        {
            Profile = profile;
            _guard = guard;
            if (!string.IsNullOrWhiteSpace(profile.ExecutablePath))
            {
                _exePath = Path.GetFullPath(profile.ExecutablePath);
                ExeName = Path.GetFileNameWithoutExtension(_exePath);
            }
            if (profile.MatchByInstallDirectory && profile.ResolveInstallRoot() is { } root && Directory.Exists(root))
                Root = Path.GetFullPath(root).TrimEnd('\\') + "\\";
        }

        public GameProfile Profile { get; }
        public string? ExeName { get; }
        public string? Root { get; }
        public bool IsValid => _exePath is not null || Root is not null;

        public MatchKind Match(string path)
        {
            if (_exePath is not null && string.Equals(path, _exePath, StringComparison.OrdinalIgnoreCase))
                return MatchKind.Primary;

            if (Root is null || !path.StartsWith(Root, StringComparison.OrdinalIgnoreCase)) return MatchKind.None;

            var file = Path.GetFileName(path);
            if (GameExecutableClassifier.IsNonGame(file) || _guard.IsProtectedProcess(path) ||
                Profile.HelperProcessNames.Contains(file, StringComparer.OrdinalIgnoreCase))
                return MatchKind.None;

            // Asıl exe tanımlı değilse klasördeki oyun süreci birincil sayılır.
            return _exePath is null ? MatchKind.Primary : MatchKind.Secondary;
        }
    }
}
