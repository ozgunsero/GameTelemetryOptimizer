using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using GameOptimizer.Core.Models;

namespace GameOptimizer.App.ViewModels;

/// <summary>Bir <see cref="GameProfile"/> için düzenleme modeli. Liste alanları satır başına bir öğe olarak düzenlenir.</summary>
public sealed partial class ProfileViewModel(GameProfile model) : ObservableObject
{
    public GameProfile Model { get; } = model;

    public IReadOnlyList<HelperProcessPolicy> HelperPolicies { get; } = Enum.GetValues<HelperProcessPolicy>();
    public IReadOnlyList<AffinityMode> AffinityModes { get; } = Enum.GetValues<AffinityMode>();

    public string Name
    {
        get => Model.Name;
        set { if (Model.Name != value) { Model.Name = value; OnPropertyChanged(); } }
    }

    public string ExecutablePath
    {
        get => Model.ExecutablePath;
        set
        {
            if (Model.ExecutablePath == value) return;
            Model.ExecutablePath = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ResolvedInstallRoot));
            if (Model.Name == "Yeni Oyun" && !string.IsNullOrEmpty(value)) Name = Path.GetFileNameWithoutExtension(value);
        }
    }

    public string? InstallDirectory
    {
        get => Model.InstallDirectory;
        set { Model.InstallDirectory = string.IsNullOrWhiteSpace(value) ? null : value; OnPropertyChanged(); OnPropertyChanged(nameof(ResolvedInstallRoot)); }
    }

    public string ResolvedInstallRoot => Model.ResolveInstallRoot() ?? "(exe seçilmedi)";

    public string? ConfigDirectory
    {
        get => Model.ConfigDirectory;
        set { Model.ConfigDirectory = string.IsNullOrWhiteSpace(value) ? null : value; OnPropertyChanged(); }
    }

    public string HelperProcessesText
    {
        get => string.Join(Environment.NewLine, Model.HelperProcessNames);
        set { Model.HelperProcessNames = SplitLines(value); OnPropertyChanged(); }
    }

    public string BackgroundProcessesText
    {
        get => string.Join(Environment.NewLine, Model.BackgroundProcessesToClose);
        set { Model.BackgroundProcessesToClose = SplitLines(value); OnPropertyChanged(); }
    }

    public string RuleSetIdsText
    {
        get => string.Join(", ", Model.Advanced.RuleSetIds);
        set
        {
            Model.Advanced.RuleSetIds = value.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            OnPropertyChanged();
        }
    }

    public string CustomAffinityMaskHex
    {
        get => Model.Advanced.CustomAffinityMask == 0 ? "" : $"0x{Model.Advanced.CustomAffinityMask:X}";
        set
        {
            var t = value.Trim();
            if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) t = t[2..];
            Model.Advanced.CustomAffinityMask = long.TryParse(t, System.Globalization.NumberStyles.HexNumber, null, out var m) ? m : 0;
            OnPropertyChanged();
        }
    }

    /// <summary>Model dışarıdan güncellendiğinde (ör. yeniden tarama) tüm bağlamaları yeniler.</summary>
    public void Refresh() => OnPropertyChanged(string.Empty);

    public string? LaunchUri
    {
        get => Model.LaunchUri;
        set { Model.LaunchUri = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); OnPropertyChanged(); }
    }

    public void AddHelper(string name)
    {
        if (Model.HelperProcessNames.Contains(name, StringComparer.OrdinalIgnoreCase)) return;
        Model.HelperProcessNames.Add(name);
        OnPropertyChanged(nameof(HelperProcessesText));
    }

    public void AddBackground(string name)
    {
        if (Model.BackgroundProcessesToClose.Contains(name, StringComparer.OrdinalIgnoreCase)) return;
        Model.BackgroundProcessesToClose.Add(name);
        OnPropertyChanged(nameof(BackgroundProcessesText));
    }

    private static List<string> SplitLines(string value) =>
        value.Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}
