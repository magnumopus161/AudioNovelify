using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.PowerUser.UI;

/// <summary>
/// Self-contained visual helpers for the power-user UI, mirroring the palette
/// subset of the app's StudioUI/StudioTheme (which are internal to the app
/// assembly and not linked here to avoid the AppServices dependency graph).
/// Theme refs reuse the app's existing "Studio*" resource keys so the palette
/// automatically matches whatever theme the host app installs.
/// </summary>
internal static class PaletteUI
{
    public static ThemeRef Surface => Theme.Ref("StudioSurface");
    public static ThemeRef SurfaceElevated => Theme.Ref("StudioSurfaceElevated");
    public static ThemeRef AccentSoft => Theme.Ref("StudioAccentSoft");
    public static ThemeRef AccentText => Theme.Ref("StudioAccentText");
    public static ThemeRef TextPrimary => Theme.Ref("StudioTextPrimary");
    public static ThemeRef TextSecondary => Theme.Ref("StudioTextSecondary");
    public static ThemeRef TextMuted => Theme.Ref("StudioTextMuted");
    public static ThemeRef Border => Theme.Ref("StudioBorder");
    public static ThemeRef BorderStrong => Theme.Ref("StudioBorderStrong");
    public static ThemeRef ModalBackdrop => Theme.Ref("StudioModalBackdrop");

    public static TextBlockElement SectionTitle(string text) =>
        TextBlock(text).FontSize(15).SemiBold().Foreground(TextPrimary);

    public static TextBlockElement MutedText(string text) =>
        TextBlock(text).FontSize(12.5).Foreground(TextSecondary).TextWrapping(TextWrapping.Wrap);

    public static TextBlockElement MicroText(string text) =>
        TextBlock(text).FontSize(11.5).Foreground(TextMuted).TextWrapping(TextWrapping.Wrap);

    public static TextBlockElement NavGroupLabel(string text) =>
        TextBlock(text.ToUpperInvariant())
            .FontSize(11)
            .SemiBold()
            .CharacterSpacing(80)
            .Foreground(TextMuted)
            .Padding(10, 8, 10, 2);

    public static Element Divider() =>
        Border(Empty())
            .MinHeight(1)
            .Background(Border)
            .HAlign(HorizontalAlignment.Stretch);

    /// <summary>
    /// Vertical-only scrolling container so long result lists never trigger
    /// horizontal scrollbars.
    /// </summary>
    public static ScrollViewerElement VScroll(Element child) =>
        ScrollViewer(child) with
        {
            HorizontalScrollMode = Microsoft.UI.Xaml.Controls.ScrollMode.Disabled,
            HorizontalScrollBarVisibility = Microsoft.UI.Xaml.Controls.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Microsoft.UI.Xaml.Controls.ScrollBarVisibility.Auto,
        };

    /// <summary>Transparent brush for row backgrounds (matches app theme key).</summary>
    public static Microsoft.UI.Xaml.Media.Brush Transparent() =>
        new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);

    /// <summary>Transparent theme ref (StudioTransparent is installed by the app theme).</summary>
    public static ThemeRef TransparentTheme() => Theme.Ref("StudioTransparent");
}