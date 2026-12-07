using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using Uno.Material;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

internal static class Material3
{
    public static readonly ThemeRef BackgroundBrush = Theme.Ref("BackgroundBrush");
    public static readonly ThemeRef SurfaceBrush = Theme.Ref("SurfaceBrush");
    public static readonly ThemeRef SurfaceVariantBrush = Theme.Ref("SurfaceVariantBrush");
    public static readonly ThemeRef OnSurfaceBrush = Theme.Ref("OnSurfaceBrush");
    public static readonly ThemeRef OnSurfaceVariantBrush = Theme.Ref("OnSurfaceVariantBrush");
    public static readonly ThemeRef OutlineVariantBrush = Theme.Ref("OutlineVariantBrush");
    public static readonly ThemeRef PrimaryBrush = Theme.Ref("PrimaryBrush");

    private static bool _resourcesInitialized;

    /// <summary>
    /// Registers Uno Material's generated resource dictionaries and merges Material 3 theme resources after Reactor's defaults.
    /// </summary>
    public static void InstallTheme()
    {
        if (!_resourcesInitialized)
        {
            global::Uno.Material.WinUI.GlobalStaticResources.Initialize();
            global::Uno.Material.WinUI.GlobalStaticResources.RegisterDefaultStyles();
            global::Uno.Material.WinUI.GlobalStaticResources.RegisterResourceDictionariesBySource();
            _resourcesInitialized = true;
        }

        var resources = Application.Current?.Resources;
        if (resources is null)
            return;

        if (!resources.MergedDictionaries.OfType<MaterialTheme>().Any())
            resources.MergedDictionaries.Add(new MaterialTheme());
    }

    public static ButtonElement MaterialFilled(this ButtonElement el) =>
        el.ApplyStyle("FilledButtonStyle");

    public static ButtonElement MaterialTonal(this ButtonElement el) =>
        el.ApplyStyle("FilledTonalButtonStyle");

    public static ButtonElement MaterialOutlined(this ButtonElement el) =>
        el.ApplyStyle("OutlinedButtonStyle");

    public static ButtonElement MaterialElevated(this ButtonElement el) =>
        el.ApplyStyle("ElevatedButtonStyle");

    public static ButtonElement MaterialText(this ButtonElement el) =>
        el.ApplyStyle("TextButtonStyle");

    public static TextBlockElement Headline(string text) =>
        TextBlock(text).ApplyStyle("HeadlineMedium").Foreground(OnSurfaceBrush);

    public static TextBlockElement TitleLarge(string text) =>
        TextBlock(text).ApplyStyle("TitleLarge").Foreground(OnSurfaceBrush);

    public static TextBlockElement TitleMedium(string text) =>
        TextBlock(text).ApplyStyle("TitleMedium").Foreground(OnSurfaceBrush);

    public static TextBlockElement TitleSmall(string text) =>
        TextBlock(text).ApplyStyle("TitleSmall").Foreground(OnSurfaceBrush);

    public static TextBlockElement Body(string text) =>
        TextBlock(text).ApplyStyle("BodyMedium").Foreground(OnSurfaceBrush);

    public static TextBlockElement BodySecondary(string text) =>
        TextBlock(text).ApplyStyle("BodyMedium").Foreground(OnSurfaceVariantBrush);

    public static TextBlockElement Label(string text) =>
        TextBlock(text).ApplyStyle("LabelMedium").Foreground(OnSurfaceVariantBrush);

    /// <summary>
    /// Wraps <paramref name="child"/> in a Material 3 outlined surface card.
    /// </summary>
    public static BorderElement Card(Element child) =>
        Border(child)
            .Background(SurfaceBrush)
            .WithBorder(OutlineVariantBrush, thickness: 1)
            .CornerRadius(12)
            .Padding(16);
}
