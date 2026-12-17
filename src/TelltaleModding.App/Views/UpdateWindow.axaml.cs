using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using TelltaleModding.App.ViewModels;

namespace TelltaleModding.App.Views;

/// <summary>The popup that offers a newer release.</summary>
public partial class UpdateWindow : Window
{
    public UpdateWindow()
    {
        InitializeComponent();
    }

    public UpdateWindow(UpdatePrompt prompt) : this()
    {
        DataContext = prompt;
    }

    /// <summary>Shows the popup over <paramref name="owner"/>. Closing it counts as Later.</summary>
    public static async Task<UpdateChoice> AskAsync(Window owner, UpdatePrompt prompt) =>
        await new UpdateWindow(prompt).ShowDialog<UpdateChoice?>(owner) ?? UpdateChoice.Later;

    private void OnDownload(object? sender, RoutedEventArgs e) => Close(UpdateChoice.Download);

    private void OnSkip(object? sender, RoutedEventArgs e) => Close(UpdateChoice.Skip);

    private void OnLater(object? sender, RoutedEventArgs e) => Close(UpdateChoice.Later);

    private void OnReleaseNotes(object? sender, RoutedEventArgs e)
    {
        if (DataContext is UpdatePrompt prompt)
            UpdatesViewModel.OpenInBrowser(prompt.Release.PageUrl);
    }

    private void OnHeaderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }
}
