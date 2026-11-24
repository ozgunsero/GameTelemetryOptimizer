using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using GameOptimizer.Core.Abstractions;

namespace GameOptimizer.Infrastructure.Platform;

/// <summary>Yönetici yetkisi denetimi ve UAC ile yeniden başlatma.</summary>
public sealed class AdminPrivilegeService : IPrivilegeService
{
    public bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public bool TryRelaunchElevated()
    {
        var exe = Environment.ProcessPath;
        if (exe is null) return false;
        try
        {
            // UseShellExecute + "runas" → ShellExecuteEx UAC istemini gösterir.
            // (UseShellExecute=false ile başlatma 740 ERROR_ELEVATION_REQUIRED verir.)
            var args = Environment.GetCommandLineArgs().Skip(1).Select(a => a.Contains(' ') ? $"\"{a}\"" : a);
            Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas",
                Arguments = string.Join(' ', args),
                WorkingDirectory = AppContext.BaseDirectory,
            })?.Dispose();
            return true;
        }
        catch (Win32Exception)
        {
            // Kullanıcı UAC istemini reddetti (ERROR_CANCELLED).
            return false;
        }
    }
}
