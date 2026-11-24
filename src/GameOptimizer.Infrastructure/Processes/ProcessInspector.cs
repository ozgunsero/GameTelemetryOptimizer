using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using GameOptimizer.Core.Models;

namespace GameOptimizer.Infrastructure.Processes;

/// <summary>
/// Süreç bilgisini, oyunun belleğine ERİŞMEDEN okur.
/// Process.MainModule kullanılmaz (PROCESS_VM_READ gerektirir ve modül listesini bellekten okur);
/// bunun yerine yalnızca PROCESS_QUERY_LIMITED_INFORMATION ile QueryFullProcessImageName çağrılır.
/// Bu hak, korumalı (PPL / anti-cheat korumalı) süreçler için de Windows tarafından resmi olarak verilir.
/// </summary>
internal static class ProcessInspector
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, [Out] char[] exeName, ref uint size);

    public static string? TryGetImagePath(int processId)
    {
        using var handle = OpenProcess(ProcessQueryLimitedInformation, false, processId);
        if (handle.IsInvalid) return null;

        // Uzun yol desteği (32K karaktere kadar). İzleme döngüsü sık çağırdığı için arabellek havuzdan alınır.
        var buffer = ArrayPool<char>.Shared.Rent(32768);
        try
        {
            var size = (uint)buffer.Length;
            return QueryFullProcessImageName(handle, 0, buffer, ref size) ? new string(buffer, 0, (int)size) : null;
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    /// <summary>Ada göre süreçleri listeler (ad ".exe" ile veya olmadan verilebilir).</summary>
    public static IReadOnlyList<RunningProcessInfo> FindByName(string processName)
    {
        var name = Path.GetFileNameWithoutExtension(processName.Trim());
        var result = new List<RunningProcessInfo>();
        foreach (var p in Process.GetProcessesByName(name))
        {
            using (p)
            {
                result.Add(new RunningProcessInfo(p.Id, p.ProcessName, TryGetImagePath(p.Id)));
            }
        }
        return result;
    }

    public static bool IsUnder(string? path, string? root)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(root)) return false;
        var normalizedRoot = Path.GetFullPath(root).TrimEnd('\\') + "\\";
        return Path.GetFullPath(path).StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }
}
