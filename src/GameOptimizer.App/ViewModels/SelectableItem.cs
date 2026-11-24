using CommunityToolkit.Mvvm.ComponentModel;

namespace GameOptimizer.App.ViewModels;

/// <summary>Kullanıcı onaylı listeler için işaretlenebilir öğe.</summary>
public sealed partial class SelectableItem(string value, string description, bool isSelected) : ObservableObject
{
    public string Value { get; } = value;
    public string Description { get; } = description;

    [ObservableProperty]
    private bool _isSelected = isSelected;
}
