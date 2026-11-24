using GameOptimizer.Core.Security;
using GameOptimizer.Infrastructure.Tasks;

namespace GameOptimizer.Tests;

public class AntiCheatGuardTests
{
    private readonly AntiCheatGuard _guard = new();

    [Theory]
    [InlineData("EasyAntiCheat.exe")]
    [InlineData("BEService_x64")]
    [InlineData("vgc")]
    [InlineData(@"C:\Games\X\EasyAntiCheat\EasyAntiCheat_EOS_Setup.exe")]
    [InlineData("SomethingAntiCheatHelper.exe")]
    public void Anti_cheat_processes_are_protected(string name) => Assert.True(_guard.IsProtectedProcess(name));

    [Theory]
    [InlineData("CrashReportClient.exe")]
    [InlineData("UnityCrashHandler64.exe")]
    [InlineData("OneDrive.exe")]
    public void Helper_processes_are_not_protected(string name) => Assert.False(_guard.IsProtectedProcess(name));

    [Theory]
    [InlineData("lsass.exe")]
    [InlineData("explorer")]
    [InlineData("MsMpEng.exe")]
    public void Critical_system_processes_are_detected(string name) => Assert.True(_guard.IsCriticalSystemProcess(name));

    [Theory]
    [InlineData("WinDefend")]
    [InlineData("vgk")]
    [InlineData("EasyAntiCheat_EOS")]
    public void Protected_services(string name) => Assert.True(_guard.IsProtectedService(name));

    [Fact]
    public void DiagTrack_is_not_protected() => Assert.False(_guard.IsProtectedService("DiagTrack"));

    [Theory]
    [InlineData("download.windowsupdate.com")]
    [InlineData("api.easyanticheat.net")]
    [InlineData("not a domain")]
    [InlineData("")]
    public void Protected_or_invalid_domains(string d) => Assert.True(_guard.IsProtectedDomain(d));

    [Fact]
    public void Analytics_domain_is_allowed() => Assert.False(_guard.IsProtectedDomain("cdp.cloud.unity3d.com"));

    [Theory]
    [InlineData("EventLog-System")]
    [InlineData("DefenderApiLogger")]
    [InlineData("UBPM")]
    public void Protected_etw_sessions(string s) => Assert.True(_guard.IsProtectedEtwSession(s));

    [Fact]
    public void Binary_files_are_never_allowed_as_config()
    {
        using var dir = new TempDir();
        var exe = Path.Combine(dir.Path, "Game.exe");
        var dll = Path.Combine(dir.Path, "Game.dll");
        File.WriteAllText(exe, "x");
        File.WriteAllText(dll, "x");

        Assert.False(_guard.IsAllowedConfigFile(exe, out _));
        Assert.False(_guard.IsAllowedConfigFile(dll, out _));
    }

    [Fact]
    public void Ini_in_normal_folder_is_allowed_but_not_in_anticheat_folder()
    {
        using var dir = new TempDir();
        var ok = Path.Combine(dir.Path, "Engine.ini");
        File.WriteAllText(ok, "[A]");
        var acDir = Directory.CreateDirectory(Path.Combine(dir.Path, "EasyAntiCheat")).FullName;
        var bad = Path.Combine(acDir, "Settings.json");
        File.WriteAllText(bad, "{}");

        Assert.True(_guard.IsAllowedConfigFile(ok, out _));
        Assert.False(_guard.IsAllowedConfigFile(bad, out _));
    }

    [Fact]
    public void Scheduled_task_xml_settings_enabled_is_parsed_ignoring_trigger_enabled()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Triggers><TimeTrigger><Enabled>true</Enabled></TimeTrigger></Triggers>
              <Settings><Enabled>false</Enabled><Hidden>true</Hidden></Settings>
            </Task>
            """;
        Assert.False(ScheduledTaskTweaker.ParseSettingsEnabled(xml));
        Assert.True(ScheduledTaskTweaker.ParseSettingsEnabled(xml.Replace("<Enabled>false</Enabled><Hidden>", "<Hidden>")));
    }
}
