using System.Diagnostics;
using System.IO;
using System.Reflection;
using CommunityToolkit.Mvvm.Input;
using GameOptimizer.Core.Models;
using GameOptimizer.Infrastructure.Persistence;

namespace GameOptimizer.App.ViewModels;

/// <summary>Hakkında sayfasında listelenen üçüncü taraf bileşen.</summary>
public sealed record ThirdPartyComponent(string Name, string Version, string License, string Copyright, string Url, string Note);

/// <summary>Hakkında: ürün bilgisi, Apache 2.0 lisansı ve üçüncü taraf lisansları.</summary>
public sealed partial class AboutViewModel
{
    private static readonly string BaseDir = AppContext.BaseDirectory;

    public AboutViewModel(AppPaths paths, UpdateViewModel updates)
    {
        Updates = updates;
        DataDirectory = paths.Root;
        var asm = typeof(AboutViewModel).Assembly;
        Version = asm.GetName().Version?.ToString(3) ?? "?";
        Copyright = asm.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright ?? "Copyright © 2026 ŞERO Teknoloji";
        Company = asm.GetCustomAttribute<AssemblyCompanyAttribute>()?.Company ?? "ŞERO Teknoloji";
        LicenseText = ReadText("LICENSE.txt");
        NoticeText = ReadText("NOTICE.txt");
        ThirdPartyText = ReadText("THIRD-PARTY-NOTICES.txt");
    }

    public UpdateViewModel Updates { get; }
    public string ProductName => "Game Telemetry & Background Optimizer";
    public string Version { get; }
    public string Copyright { get; }
    public string Company { get; }
    public string LicenseName => "Apache License 2.0";
    public string RepositoryUrl => "https://github.com/ozgunsero/GameTelemetryOptimizer";
    public RuntimeSupportInfo Runtime { get; } = RuntimeSupport.Current();
    public string DataDirectory { get; }

    public string LicenseText { get; }
    public string NoticeText { get; }
    public string ThirdPartyText { get; }

    public IReadOnlyList<ThirdPartyComponent> Components { get; } =
    [
        new("WPF-UI", "4.3.0", "MIT", "Copyright (C) 2021-2026 Leszek Pomianowski and WPF UI Contributors",
            "https://github.com/lepoco/wpfui", "Fluent arayüz kontrolleri, Mica, gezinme"),
        new("CommunityToolkit.Mvvm", "8.4.2", "MIT", "Copyright (c) .NET Foundation and Contributors",
            "https://github.com/CommunityToolkit/dotnet", "MVVM altyapısı"),
        new("Microsoft.Extensions.DependencyInjection", "10.0.15 / 11.0.0", "MIT", "Copyright (c) .NET Foundation and Contributors",
            "https://github.com/dotnet/runtime", "Bağımlılık enjeksiyonu"),
        new("System.ServiceProcess.ServiceController", "10.0.15 / 11.0.0", "MIT", "Copyright (c) .NET Foundation and Contributors",
            "https://github.com/dotnet/runtime", "Windows servis yönetimi"),
        new(".NET Runtime / Windows Desktop Runtime", "10.0.15", "MIT", "Copyright (c) .NET Foundation and Contributors",
            "https://github.com/dotnet/runtime", "Yalnızca self-contained pakette dağıtılır"),
    ];

    /// <summary>Yalnızca bu sayfadaki bilinen https adreslerini, tarayıcıyı yönetici OLMADAN açar.</summary>
    [RelayCommand]
    private void OpenUrl(string? url)
    {
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return;
        var known = Components.Select(c => c.Url).Append(RepositoryUrl).Append("https://www.apache.org/licenses/LICENSE-2.0");
        if (!known.Contains(url, StringComparer.OrdinalIgnoreCase)) return;
        StartViaExplorer(uri.AbsoluteUri);
    }

    [RelayCommand]
    private void OpenDataDirectory() => StartViaExplorer(DataDirectory);

    [RelayCommand]
    private void OpenInstallDirectory() => StartViaExplorer(BaseDir);

    private static void StartViaExplorer(string target)
    {
        // Yükseltilmiş süreçten doğrudan açmak tarayıcıyı/Gezgin'i yönetici olarak başlatırdı.
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        var psi = new ProcessStartInfo(explorer) { UseShellExecute = false };
        psi.ArgumentList.Add(target);
        Process.Start(psi)?.Dispose();
    }

    /// <summary>Lisans metnini exe'ye gömülü kaynaktan okur (tek dosyalık dağıtımda da çalışır).</summary>
    private static string ReadText(string fileName)
    {
        using var stream = typeof(AboutViewModel).Assembly.GetManifestResourceStream("Licenses." + fileName);
        if (stream is null) return $"{fileName} uygulamaya gömülü bulunamadı. Lisans metni depo kökünde yer alır.";
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
