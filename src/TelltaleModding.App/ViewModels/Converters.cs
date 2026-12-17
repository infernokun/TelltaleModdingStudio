using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace TelltaleModding.App.ViewModels;

/// <summary>Small one-way converters used by the views.</summary>
public static class Converters
{
    private static readonly IBrush AccentBrush = new SolidColorBrush(Color.Parse("#F0545C"));
    private static readonly IBrush LineBrush = new SolidColorBrush(Color.Parse("#272C37"));

    /// <summary>Accent border for the active game card.</summary>
    public static readonly IValueConverter ActiveBorder =
        new FuncValueConverter<bool, IBrush>(active => active ? AccentBrush : LineBrush);

    public static readonly IValueConverter OpeningLabel =
        new FuncValueConverter<bool, string>(busy => busy ? "Opening…" : "Open");

    /// <summary>What the empty character viewer says.</summary>
    public static readonly IValueConverter EmptyViewer =
        new FuncValueConverter<bool, string>(hasSource => hasSource
            ? "Pick a character to load their model."
            : "Open a game from Home to start.");

    /// <summary>Speed multiplier label.</summary>
    public static readonly IValueConverter SpeedLabel =
        new FuncValueConverter<double, string>(speed => $"{speed:0.##}×");

    public static readonly IValueConverter Upper =
        new FuncValueConverter<string, string>(text => text?.ToUpperInvariant() ?? "");

    /// <summary>An icon for a release notes heading.</summary>
    public static readonly IValueConverter NoteIcon =
        new FuncValueConverter<string, Geometry?>(title =>
        {
            var t = title?.ToLowerInvariant() ?? "";
            var key =
                t.Contains("new") ? "IconSparkle"
                : t.Contains("fix") ? "IconBug"
                : t.Contains("perform") ? "IconSpeed"
                : t.Contains("home") ? "IconHome"
                : t.Contains("character") ? "IconPerson"
                : t.Contains("scene") ? "IconLandscape"
                : t.Contains("dialog") ? "IconChat"
                : t.Contains("script") ? "IconCode"
                : t.Contains("asset") ? "IconGrid"
                : t.StartsWith("mod") ? "IconBuild"
                : t.Contains("setting") ? "IconSettings"
                : t.Contains("download") ? "IconExport"
                : "IconList";
            return Application.Current?.FindResource(key) as Geometry;
        });
}
