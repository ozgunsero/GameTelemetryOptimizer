using System.Diagnostics;
using System.Globalization;
using System.Text;
using GameOptimizer.Core.Abstractions;
using GameOptimizer.Core.Models;

namespace GameOptimizer.Infrastructure.Platform;

/// <summary>
/// Resmi Windows araçlarını yalnızca System32'deki TAM YOLDAN çalıştırır (PATH ele geçirmesine karşı).
/// Argümanlar ArgumentList ile verilir; kabuk (cmd.exe) kullanılmaz, enjeksiyon riski yoktur.
/// </summary>
public sealed class CommandRunner(IAppLogger log) : ICommandRunner
{
    private static readonly HashSet<string> AllowedTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "sc.exe", "schtasks.exe", "netsh.exe", "powercfg.exe", "logman.exe", "ipconfig.exe",
    };

    public async Task<CommandResult> RunAsync(string tool, IEnumerable<string> arguments, TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        if (!AllowedTools.Contains(tool))
            throw new InvalidOperationException($"İzin verilmeyen araç: {tool}");

        var exe = Path.Combine(Environment.SystemDirectory, tool);
        if (!File.Exists(exe)) throw new FileNotFoundException("Sistem aracı bulunamadı.", exe);

        var oem = GetOemEncoding();
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = oem,
            StandardErrorEncoding = oem,
        };
        foreach (var a in arguments) psi.ArgumentList.Add(a);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"{tool} başlatılamadı.");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout ?? TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* yoksay */ }
            throw new TimeoutException($"{tool} zaman aşımına uğradı.");
        }

        var result = new CommandResult(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
        if (!result.Succeeded)
            log.Warn($"{tool} {string.Join(' ', psi.ArgumentList)} → çıkış kodu {result.ExitCode}: {Trim(result.StdErr + result.StdOut)}");
        return result;
    }

    private static Encoding GetOemEncoding()
    {
        try { return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage); }
        catch { return Encoding.UTF8; } // CodePagesEncodingProvider kayıtlı değilse
    }

    private static string Trim(string s)
    {
        s = s.Replace('\0', ' ').Trim();
        return s.Length > 300 ? s[..300] + "…" : s;
    }
}
