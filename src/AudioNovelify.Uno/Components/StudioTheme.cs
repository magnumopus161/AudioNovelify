using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace AudioNovelify.Uno.Components;

internal static class StudioTheme
{
    private const string InstalledMarkerKey = "StudioThemeInstalled";

    public static readonly ThemeRef Bg = Theme.Ref("StudioBg");
    public static readonly ThemeRef SidebarBg = Theme.Ref("StudioSidebarBg");
    public static readonly ThemeRef Surface = Theme.Ref("StudioSurface");
    public static readonly ThemeRef SurfaceElevated = Theme.Ref("StudioSurfaceElevated");
    public static readonly ThemeRef SurfaceHover = Theme.Ref("StudioSurfaceHover");
    public static readonly ThemeRef SurfacePressed = Theme.Ref("StudioSurfacePressed");

    public static readonly ThemeRef Border = Theme.Ref("StudioBorder");
    public static readonly ThemeRef BorderStrong = Theme.Ref("StudioBorderStrong");

    public static readonly ThemeRef TextPrimary = Theme.Ref("StudioTextPrimary");
    public static readonly ThemeRef TextSecondary = Theme.Ref("StudioTextSecondary");
    public static readonly ThemeRef TextMuted = Theme.Ref("StudioTextMuted");

    public static readonly ThemeRef Accent = Theme.Ref("StudioAccent");
    public static readonly ThemeRef AccentHover = Theme.Ref("StudioAccentHover");
    public static readonly ThemeRef AccentPressed = Theme.Ref("StudioAccentPressed");
    public static readonly ThemeRef AccentSoft = Theme.Ref("StudioAccentSoft");
    public static readonly ThemeRef AccentText = Theme.Ref("StudioAccentText");
    public static readonly ThemeRef OnAccent = Theme.Ref("StudioOnAccent");

    public static readonly ThemeRef Danger = Theme.Ref("StudioDanger");
    public static readonly ThemeRef DangerHover = Theme.Ref("StudioDangerHover");
    public static readonly ThemeRef DangerPressed = Theme.Ref("StudioDangerPressed");
    public static readonly ThemeRef DangerSoft = Theme.Ref("StudioDangerSoft");
    public static readonly ThemeRef DangerBorder = Theme.Ref("StudioDangerBorder");
    public static readonly ThemeRef DangerText = Theme.Ref("StudioDangerText");

    public static readonly ThemeRef Success = Theme.Ref("StudioSuccess");
    public static readonly ThemeRef SuccessSoft = Theme.Ref("StudioSuccessSoft");
    public static readonly ThemeRef SuccessText = Theme.Ref("StudioSuccessText");

    public static readonly ThemeRef Warning = Theme.Ref("StudioWarning");
    public static readonly ThemeRef WarningSoft = Theme.Ref("StudioWarningSoft");
    public static readonly ThemeRef WarningText = Theme.Ref("StudioWarningText");

    public static readonly ThemeRef BadgeBg = Theme.Ref("StudioBadgeBg");
    public static readonly ThemeRef BadgeFg = Theme.Ref("StudioBadgeFg");
    public static readonly ThemeRef Transparent = Theme.Ref("StudioTransparent");
    public static readonly ThemeRef ModalBackdrop = Theme.Ref("StudioModalBackdrop");

    /// <summary>
    /// Installs custom Dark and Light theme palettes and native control brush overrides.
    /// </summary>
    public static void InstallTheme()
    {
        var resources = Application.Current?.Resources;
        if (resources is null)
            return;

        if (resources.MergedDictionaries.Any(d => d.ContainsKey(InstalledMarkerKey)))
            return;

        var root = new ResourceDictionary
        {
            [InstalledMarkerKey] = true,
            ["ControlCornerRadius"] = new CornerRadius(8),
            ["OverlayCornerRadius"] = new CornerRadius(10),
        };
        root.ThemeDictionaries["Dark"] = BuildDictionary(isDark: true);
        root.ThemeDictionaries["Light"] = BuildDictionary(isDark: false);
        root.ThemeDictionaries["Default"] = BuildDictionary(isDark: true);

        resources.MergedDictionaries.Add(root);
    }

    private static ResourceDictionary BuildDictionary(bool isDark)
    {
        var bg = Brush(isDark ? "#0E1015" : "#F5F6F8");
        var sidebarBg = Brush(isDark ? "#13161E" : "#FFFFFF");
        var surface = Brush(isDark ? "#181C26" : "#FFFFFF");
        var surfaceElevated = Brush(isDark ? "#1E2432" : "#F9FAFB");
        var surfaceHover = Brush(isDark ? "#252C3D" : "#EEF0F4");
        var surfacePressed = Brush(isDark ? "#2C3448" : "#E2E6EE");

        var border = Brush(isDark ? "#272E3F" : "#E2E6EE");
        var borderStrong = Brush(isDark ? "#3A455E" : "#CBD2DF");

        var textPrimary = Brush(isDark ? "#F1F4F9" : "#111827");
        var textSecondary = Brush(isDark ? "#A3AEBF" : "#4B5563");
        var textMuted = Brush(isDark ? "#6E7B91" : "#6B7280");

        var accent = Brush(isDark ? "#6366F1" : "#4F46E5");
        var accentHover = Brush(isDark ? "#7578F5" : "#4338CA");
        var accentPressed = Brush(isDark ? "#4F52E0" : "#3730A3");
        var accentSoft = Brush(isDark ? "#222547" : "#EEF2FF");
        var accentText = Brush(isDark ? "#A5B4FC" : "#4338CA");
        var onAccent = Brush("#FFFFFF");

        var danger = Brush(isDark ? "#EF4444" : "#DC2626");
        var dangerHover = Brush(isDark ? "#DC2626" : "#B91C1C");
        var dangerPressed = Brush(isDark ? "#B91C1C" : "#991B1B");
        var dangerSoft = Brush(isDark ? "#2F191E" : "#FEF2F2");
        var dangerBorder = Brush(isDark ? "#5B232B" : "#FECACA");
        var dangerText = Brush(isDark ? "#FCA5A5" : "#B91C1C");

        var success = Brush(isDark ? "#10B981" : "#059669");
        var successSoft = Brush(isDark ? "#122B24" : "#ECFDF5");
        var successText = Brush(isDark ? "#6EE7B7" : "#047857");

        var warning = Brush(isDark ? "#F59E0B" : "#D97706");
        var warningSoft = Brush(isDark ? "#2E2414" : "#FFFBEB");
        var warningText = Brush(isDark ? "#FCD34D" : "#B45309");

        var badgeBg = Brush(isDark ? "#232938" : "#EEF0F4");
        var badgeFg = Brush(isDark ? "#B8C2D4" : "#374151");
        var transparent = Brush("#00000000");
        var modalBackdrop = Brush(isDark ? "#A607090D" : "#80111827");

        return new ResourceDictionary
        {
            ["StudioBg"] = bg,
            ["StudioSidebarBg"] = sidebarBg,
            ["StudioSurface"] = surface,
            ["StudioSurfaceElevated"] = surfaceElevated,
            ["StudioSurfaceHover"] = surfaceHover,
            ["StudioSurfacePressed"] = surfacePressed,

            ["StudioBorder"] = border,
            ["StudioBorderStrong"] = borderStrong,

            ["StudioTextPrimary"] = textPrimary,
            ["StudioTextSecondary"] = textSecondary,
            ["StudioTextMuted"] = textMuted,

            ["StudioAccent"] = accent,
            ["StudioAccentHover"] = accentHover,
            ["StudioAccentPressed"] = accentPressed,
            ["StudioAccentSoft"] = accentSoft,
            ["StudioAccentText"] = accentText,
            ["StudioOnAccent"] = onAccent,

            ["StudioDanger"] = danger,
            ["StudioDangerHover"] = dangerHover,
            ["StudioDangerPressed"] = dangerPressed,
            ["StudioDangerSoft"] = dangerSoft,
            ["StudioDangerBorder"] = dangerBorder,
            ["StudioDangerText"] = dangerText,

            ["StudioSuccess"] = success,
            ["StudioSuccessSoft"] = successSoft,
            ["StudioSuccessText"] = successText,

            ["StudioWarning"] = warning,
            ["StudioWarningSoft"] = warningSoft,
            ["StudioWarningText"] = warningText,

            ["StudioBadgeBg"] = badgeBg,
            ["StudioBadgeFg"] = badgeFg,
            ["StudioTransparent"] = transparent,
            ["StudioModalBackdrop"] = modalBackdrop,

            ["ApplicationPageBackgroundThemeBrush"] = bg,

            ["TextControlBackground"] = surfaceElevated,
            ["TextControlBackgroundPointerOver"] = surfaceHover,
            ["TextControlBackgroundFocused"] = surface,
            ["TextControlBackgroundDisabled"] = surface,
            ["TextControlBorderBrush"] = border,
            ["TextControlBorderBrushPointerOver"] = borderStrong,
            ["TextControlBorderBrushFocused"] = accent,
            ["TextControlForeground"] = textPrimary,
            ["TextControlForegroundPointerOver"] = textPrimary,
            ["TextControlForegroundFocused"] = textPrimary,
            ["TextControlPlaceholderForeground"] = textMuted,
            ["TextControlPlaceholderForegroundPointerOver"] = textMuted,
            ["TextControlPlaceholderForegroundFocused"] = textMuted,
            ["TextControlHeaderForeground"] = textSecondary,

            ["ComboBoxBackground"] = surfaceElevated,
            ["ComboBoxBackgroundPointerOver"] = surfaceHover,
            ["ComboBoxBackgroundPressed"] = surfacePressed,
            ["ComboBoxBorderBrush"] = border,
            ["ComboBoxBorderBrushPointerOver"] = borderStrong,
            ["ComboBoxBorderBrushPressed"] = accent,
            ["ComboBoxForeground"] = textPrimary,
            ["ComboBoxDropDownBackground"] = surface,
            ["ComboBoxDropDownBorderBrush"] = borderStrong,

            ["ProgressBarForeground"] = accent,
            ["ProgressBarBackground"] = border,

            ["ButtonBackground"] = surfaceElevated,
            ["ButtonBackgroundPointerOver"] = surfaceHover,
            ["ButtonBackgroundPressed"] = surfacePressed,
            ["ButtonForeground"] = textPrimary,
            ["ButtonForegroundPointerOver"] = textPrimary,
            ["ButtonForegroundPressed"] = textPrimary,
            ["ButtonBorderBrush"] = border,
            ["ButtonBorderBrushPointerOver"] = borderStrong,
            ["ButtonBorderBrushPressed"] = borderStrong,
        };
    }

    private static SolidColorBrush Brush(string hex)
    {
        var span = hex.AsSpan().TrimStart('#');
        byte a = 255;
        int offset = 0;
        if (span.Length == 8)
        {
            a = Convert.ToByte(span[..2].ToString(), 16);
            offset = 2;
        }
        var r = Convert.ToByte(span.Slice(offset, 2).ToString(), 16);
        var g = Convert.ToByte(span.Slice(offset + 2, 2).ToString(), 16);
        var b = Convert.ToByte(span.Slice(offset + 4, 2).ToString(), 16);
        return new SolidColorBrush(Color.FromArgb(a, r, g, b));
    }
}
