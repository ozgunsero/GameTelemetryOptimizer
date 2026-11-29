using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Wpf.Ui;
using Wpf.Ui.Controls;
using FluentMessageBox = Wpf.Ui.Controls.MessageBox;
using FluentMessageBoxResult = Wpf.Ui.Controls.MessageBoxResult;

namespace GameOptimizer.App.Services;

public enum NotifyKind
{
    Info,
    Success,
    Warning,
    Error,
}

public interface IDialogService
{
    Task<bool> ConfirmAsync(string title, string message, string confirmText = "Devam", bool warning = false);
    Task InfoAsync(string title, string message);
    Task ErrorAsync(string title, string message);
    string? PickExecutable(string? initialPath = null);
    string? PickFolder(string? initialPath = null);
    string? PickImage();
    /// <summary>Pencerenin altında kısa süreli Fluent bildirimi (snackbar).</summary>
    void Notify(string title, string message, NotifyKind kind = NotifyKind.Info);
}

/// <summary>Windows 11 Fluent tarzı diyaloglar (WPF-UI MessageBox) ve snackbar bildirimleri.</summary>
public sealed class DialogService(ISnackbarService snackbar) : IDialogService
{
    public async Task<bool> ConfirmAsync(string title, string message, string confirmText = "Devam", bool warning = false)
    {
        var box = Create(title, message);
        box.PrimaryButtonText = confirmText;
        box.PrimaryButtonAppearance = warning ? ControlAppearance.Caution : ControlAppearance.Primary;
        box.CloseButtonText = "Vazgeç";
        return await box.ShowDialogAsync() == FluentMessageBoxResult.Primary;
    }

    public async Task InfoAsync(string title, string message)
    {
        var box = Create(title, message);
        box.CloseButtonText = "Tamam";
        box.IsPrimaryButtonEnabled = false;
        await box.ShowDialogAsync();
    }

    public async Task ErrorAsync(string title, string message)
    {
        var box = Create(title, message);
        box.CloseButtonText = "Kapat";
        box.CloseButtonAppearance = ControlAppearance.Danger;
        box.IsPrimaryButtonEnabled = false;
        await box.ShowDialogAsync();
    }

    public string? PickExecutable(string? initialPath = null)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Oyunun çalıştırılabilir dosyasını seçin",
            Filter = "Uygulama (*.exe)|*.exe",
            CheckFileExists = true,
        };
        if (!string.IsNullOrEmpty(initialPath) && Directory.Exists(Path.GetDirectoryName(initialPath)))
            dlg.InitialDirectory = Path.GetDirectoryName(initialPath);
        return dlg.ShowDialog(Owner) == true ? dlg.FileName : null;
    }

    public string? PickFolder(string? initialPath = null)
    {
        var dlg = new OpenFolderDialog { Title = "Klasör seçin" };
        if (!string.IsNullOrEmpty(initialPath) && Directory.Exists(initialPath)) dlg.InitialDirectory = initialPath;
        return dlg.ShowDialog(Owner) == true ? dlg.FolderName : null;
    }

    public string? PickImage()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Oyun görseli seçin",
            Filter = "Resimler (*.png;*.jpg;*.jpeg;*.bmp;*.webp;*.ico)|*.png;*.jpg;*.jpeg;*.bmp;*.webp;*.ico",
            CheckFileExists = true,
        };
        return dlg.ShowDialog(Owner) == true ? dlg.FileName : null;
    }

    public void Notify(string title, string message, NotifyKind kind = NotifyKind.Info)
    {
        var (appearance, symbol) = kind switch
        {
            NotifyKind.Success => (ControlAppearance.Success, SymbolRegular.CheckmarkCircle24),
            NotifyKind.Warning => (ControlAppearance.Caution, SymbolRegular.Warning24),
            NotifyKind.Error => (ControlAppearance.Danger, SymbolRegular.ErrorCircle24),
            _ => (ControlAppearance.Secondary, SymbolRegular.Info24),
        };

        void Show() => snackbar.Show(title, message, appearance, new SymbolIcon(symbol), TimeSpan.FromSeconds(6));
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) Show();
        else dispatcher.BeginInvoke(Show);
    }

    private static Window? Owner
    {
        get
        {
            var main = System.Windows.Application.Current?.MainWindow;
            return main is { IsLoaded: true, IsVisible: true } ? main : null;
        }
    }

    private static FluentMessageBox Create(string title, string message)
    {
        var text = new System.Windows.Controls.TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 520 };
        var box = new FluentMessageBox
        {
            Title = title,
            Content = new ScrollViewer
            {
                Content = text,
                MaxHeight = 440,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            },
            MaxWidth = 600,
        };
        if (Owner is { } owner) box.Owner = owner;
        return box;
    }
}
