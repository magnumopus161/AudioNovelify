using AudioNovelify.Infrastructure;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;
using WinUI = Microsoft.UI.Xaml.Controls;

namespace AudioNovelify.Uno.Components;

internal enum BadgeTone
{
    Neutral,
    Accent,
    Success,
    Warning,
    Danger,
}

internal static class StudioUI
{
    public static TextBlockElement PageTitle(string text) =>
        TextBlock(text).FontSize(22).SemiBold().Foreground(StudioTheme.TextPrimary);

    public static TextBlockElement PageSubtitle(string text) =>
        TextBlock(text).FontSize(13).Foreground(StudioTheme.TextSecondary).TextWrapping(TextWrapping.Wrap);

    public static TextBlockElement SectionTitle(string text) =>
        TextBlock(text).FontSize(15).SemiBold().Foreground(StudioTheme.TextPrimary);

    public static TextBlockElement CardTitle(string text) =>
        TextBlock(text).FontSize(14).SemiBold().Foreground(StudioTheme.TextPrimary);

    public static TextBlockElement FieldLabel(string text) =>
        TextBlock(text).FontSize(12).SemiBold().Foreground(StudioTheme.TextSecondary);

    public static TextBlockElement BodyText(string text) =>
        TextBlock(text).FontSize(13.5).Foreground(StudioTheme.TextPrimary).TextWrapping(TextWrapping.Wrap);

    public static TextBlockElement MutedText(string text) =>
        TextBlock(text).FontSize(12.5).Foreground(StudioTheme.TextSecondary).TextWrapping(TextWrapping.Wrap);

    public static TextBlockElement MicroText(string text) =>
        TextBlock(text).FontSize(11.5).Foreground(StudioTheme.TextMuted).TextWrapping(TextWrapping.Wrap);

    public static TextBlockElement NavGroupLabel(string text) =>
        TextBlock(text.ToUpperInvariant())
            .FontSize(11)
            .SemiBold()
            .CharacterSpacing(80)
            .Foreground(StudioTheme.TextMuted)
            .Padding(10, 8, 10, 2);

    /// <summary>
    /// Creates a vertical-only scrolling container so wrapped content never triggers horizontal scrollbars.
    /// </summary>
    public static ScrollViewerElement VScroll(Element child) =>
        ScrollViewer(child) with
        {
            HorizontalScrollMode = WinUI.ScrollMode.Disabled,
            HorizontalScrollBarVisibility = WinUI.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = WinUI.ScrollBarVisibility.Auto,
        };

    /// <summary>
    /// Lays children out in a row that wraps onto new lines when space runs out.
    /// </summary>
    public static FlexElement Wrap(double columnGap, double rowGap, params Element[] children) =>
        FlexRow(children) with
        {
            Wrap = FlexWrap.Wrap,
            ColumnGap = columnGap,
            RowGap = rowGap,
        };

    /// <summary>
    /// Arranges proportional columns using a native WinUI Grid.
    /// </summary>
    public static GridElement Columns(double spacing, params (GridSize Size, Element Child)[] cols)
    {
        var sizes = new GridSize[cols.Length];
        var children = new Element[cols.Length];
        for (var i = 0; i < cols.Length; i++)
        {
            sizes[i] = cols[i].Size;
            children[i] = cols[i].Child.Grid(column: i);
        }

        return Grid(columns: sizes, rows: [GridSize.Star(1)], children: children) with
        {
            ColumnSpacing = spacing,
        };
    }

    /// <summary>
    /// Arranges sized rows using a native WinUI Grid.
    /// </summary>
    public static GridElement Rows(double spacing, params (GridSize Size, Element Child)[] rows)
    {
        var sizes = new GridSize[rows.Length];
        var children = new Element[rows.Length];
        for (var i = 0; i < rows.Length; i++)
        {
            sizes[i] = rows[i].Size;
            children[i] = rows[i].Child.Grid(row: i);
        }

        return Grid(columns: [GridSize.Star(1)], rows: sizes, children: children) with
        {
            RowSpacing = spacing,
        };
    }

    /// <summary>
    /// Builds a full-height workspace shell with a sticky header bar, optional status banner, and body area.
    /// </summary>
    public static Element WorkspacePage(
        string title,
        string? subtitle,
        Element? actions,
        string? status,
        Element body,
        bool scrollableBody = true,
        double? maxWidth = null,
        Element? contextStrip = null,
        Element? belowHeader = null)
    {
        var titleBlock = string.IsNullOrWhiteSpace(subtitle)
            ? (Element)PageTitle(title)
            : VStack(4, PageTitle(title), PageSubtitle(subtitle));
        var headerStack = contextStrip is null
            ? titleBlock
            : VStack(6, contextStrip, titleBlock);

        var headerRow = actions is null
            ? headerStack
            // Actions sit beside the title while both fit and wrap below it otherwise,
            // so a long action bar can never squeeze the subtitle into a sliver.
            : Wrap(16, 10,
                headerStack.Flex(grow: 1, shrink: 1, basis: 360),
                actions.Flex(shrink: 1)) with { AlignItems = FlexAlign.Center };

        var headerBar = Border(
                VStack(0,
                    Border(headerRow).Padding(28, 16),
                    belowHeader is null ? Empty() : Border(belowHeader).Padding(28, 0, 28, 12),
                    Divider()))
            .Background(StudioTheme.SidebarBg);

        var banner = string.IsNullOrWhiteSpace(status)
            ? Empty()
            : Border(StatusBanner(status)).Padding(28, 12, 28, 0);

        Element contentArea;
        if (scrollableBody)
        {
            Element padded = Border(body).Padding(28, 20);
            if (maxWidth is double mw)
                padded = padded.MaxWidth(mw).HAlign(HorizontalAlignment.Stretch);
            contentArea = VScroll(padded);
        }
        else
        {
            contentArea = Border(body).Padding(24, 20);
        }

        return Rows(0,
                (GridSize.Auto, headerBar),
                (GridSize.Auto, banner),
                (GridSize.Star(1), contentArea))
            .Background(StudioTheme.Bg);
    }

    /// <summary>
    /// Wraps a project-scoped workspace page with an interactive project breadcrumb strip and live item counts.
    /// </summary>
    public static Element ProjectWorkspacePage(
        ProjectWorkspaceContext projectCtx,
        ProjectRow project,
        string sectionTitle,
        string? subtitle,
        Element? actions,
        string? status,
        Element body,
        bool scrollableBody = true,
        double? maxWidth = null)
    {
        var crumbItems = new List<Element>
        {
            Button("Projects", () => projectCtx.NavigateTo("projects")).GhostButton().Padding(6, 2),
            MutedText("›").VAlign(VerticalAlignment.Center),
            Border(HStack(6,
                    Icon("Folder").Foreground(StudioTheme.AccentText),
                    TextBlock(project.Name).FontSize(12).SemiBold().Foreground(StudioTheme.AccentText)))
                .Background(StudioTheme.AccentSoft)
                .WithBorder(StudioTheme.Accent, 1)
                .CornerRadius(6)
                .Padding(9, 3)
                .VAlign(VerticalAlignment.Center),
            MutedText("›").VAlign(VerticalAlignment.Center),
            TextBlock(sectionTitle).FontSize(12).SemiBold().Foreground(StudioTheme.TextSecondary).VAlign(VerticalAlignment.Center),
        };

        if (projectCtx.Projects.FirstOrDefault(p => p.Id == project.Id) is { } summary)
        {
            crumbItems.Add(Badge($"{summary.ScriptCount} chunks · {summary.CharacterCount} chars · {summary.RenderedCount} rendered"));
        }

        var contextStrip = Wrap(8, 6, crumbItems.ToArray()) with { AlignItems = FlexAlign.Center };
        // Full width under the title, so the five steps fit on one line beside no actions.
        Element? steps = sectionTitle is "Script" or "Characters & Voices" or "Editor" or "Result"
            ? Component<WorkflowBar>().WithKey($"workflow-{project.Id}-{sectionTitle}")
            : null;
        return WorkspacePage(sectionTitle, subtitle, actions, status, body, scrollableBody, maxWidth, contextStrip, steps);
    }

    /// <summary>
    /// Creates an in-tree modal overlay dialog centered over a dimmed backdrop.
    /// </summary>
    public static Element ModalOverlay(
        string title,
        string? subtitle,
        Element body,
        Element footer,
        Action onClose,
        string? status = null,
        bool canClose = true,
        double maxWidth = 480)
    {
        var titleEl = string.IsNullOrWhiteSpace(subtitle)
            ? (Element)SectionTitle(title)
            : VStack(4, SectionTitle(title), MutedText(subtitle));

        var headerWithCloseBtn = Columns(12,
            (GridSize.Star(1), titleEl.VAlign(VerticalAlignment.Center)),
            (GridSize.Auto, Button("✕", onClose).AutomationName("Close dialog").AutomationId("modal-close").GhostButton().IsEnabled(canClose).VAlign(VerticalAlignment.Top)));

        var dialogChildren = new List<Element>
        {
            headerWithCloseBtn,
            Divider(),
            body,
        };
        if (!string.IsNullOrWhiteSpace(status))
            dialogChildren.Add(StatusBanner(status));
        dialogChildren.Add(Divider());
        dialogChildren.Add(footer);

        var dialogCard = Border(VStack(16, dialogChildren.ToArray()))
            .Background(StudioTheme.Surface)
            .WithBorder(StudioTheme.BorderStrong, 1)
            .CornerRadius(14)
            .Padding(22)
            .MaxWidth(maxWidth)
            .HAlign(HorizontalAlignment.Stretch)
            .VAlign(VerticalAlignment.Center);

        var backdrop = Border(Empty())
            .Background(StudioTheme.ModalBackdrop)
            .HAlign(HorizontalAlignment.Stretch)
            .VAlign(VerticalAlignment.Stretch)
            .Grid(row: 0, column: 0);

        var cardWrapper = Border(dialogCard)
            .Padding(24)
            .HAlign(HorizontalAlignment.Stretch)
            .VAlign(VerticalAlignment.Stretch)
            .Grid(row: 0, column: 0);

        return Grid(
            columns: [GridSize.Star(1)],
            rows: [GridSize.Star(1)],
            children: [backdrop, cardWrapper]);
    }

    /// <summary>
    /// Hosts a workspace page inside a persistent Grid container so showing a modal preserves underlying page state.
    /// </summary>
    public static Element WithModal(Element page, Element? modal)
    {
        Element[] children = modal is null
            ? [page.Grid(row: 0, column: 0)]
            : [page.Grid(row: 0, column: 0), modal.Grid(row: 0, column: 0)];

        return Grid(
            columns: [GridSize.Star(1)],
            rows: [GridSize.Star(1)],
            children: children);
    }

    public static Element EmptyState(string title, string description) =>
        Border(VStack(4, CardTitle(title), MutedText(description)))
            .Background(StudioTheme.SurfaceElevated)
            .WithBorder(StudioTheme.Border, 1)
            .CornerRadius(10)
            .Padding(24, 28);

    public static Element PathInputRow(
        string value,
        Action<string> onChanged,
        string placeholder,
        string header,
        Action<string> onPicked,
        bool isEnabled = true) =>
        Columns(8,
            (GridSize.Star(1), TextBox(value, onChanged, placeholderText: placeholder, header: header).StudioInput()),
            (GridSize.Auto, ReactorHelpers.BrowseFileButton("Browse...", onPicked, isEnabled: isEnabled)
                .VAlign(VerticalAlignment.Bottom)));

    public static ButtonElement PrimaryButton(this ButtonElement el) =>
        ApplyButtonStyle(
            el.FontWeight(new Windows.UI.Text.FontWeight(600)).Padding(16, 8),
            bg: StudioTheme.Accent,
            bgHover: StudioTheme.AccentHover,
            bgPressed: StudioTheme.AccentPressed,
            fg: StudioTheme.OnAccent,
            fgHover: StudioTheme.OnAccent,
            fgPressed: StudioTheme.OnAccent,
            border: StudioTheme.Accent,
            borderHover: StudioTheme.AccentHover,
            borderPressed: StudioTheme.AccentPressed,
            borderThickness: 1);

    public static ButtonElement SecondaryButton(this ButtonElement el) =>
        ApplyButtonStyle(
            el.Padding(14, 8),
            bg: StudioTheme.SurfaceElevated,
            bgHover: StudioTheme.SurfaceHover,
            bgPressed: StudioTheme.SurfacePressed,
            fg: StudioTheme.TextPrimary,
            fgHover: StudioTheme.TextPrimary,
            fgPressed: StudioTheme.TextPrimary,
            border: StudioTheme.Border,
            borderHover: StudioTheme.BorderStrong,
            borderPressed: StudioTheme.BorderStrong,
            borderThickness: 1);

    public static ButtonElement GhostButton(this ButtonElement el) =>
        ApplyButtonStyle(
            el.Padding(12, 7),
            bg: StudioTheme.Transparent,
            bgHover: StudioTheme.SurfaceHover,
            bgPressed: StudioTheme.SurfacePressed,
            fg: StudioTheme.TextSecondary,
            fgHover: StudioTheme.TextPrimary,
            fgPressed: StudioTheme.TextPrimary,
            border: StudioTheme.Transparent,
            borderHover: StudioTheme.Transparent,
            borderPressed: StudioTheme.Transparent,
            borderThickness: 0);

    public static ButtonElement DangerButton(this ButtonElement el) =>
        ApplyButtonStyle(
            el.Padding(12, 7),
            bg: StudioTheme.DangerSoft,
            bgHover: StudioTheme.Danger,
            bgPressed: StudioTheme.DangerPressed,
            fg: StudioTheme.DangerText,
            fgHover: StudioTheme.OnAccent,
            fgPressed: StudioTheme.OnAccent,
            border: StudioTheme.DangerBorder,
            borderHover: StudioTheme.Danger,
            borderPressed: StudioTheme.DangerPressed,
            borderThickness: 1);

    /// <summary>
    /// Creates a custom sidebar navigation button with active indicator bar and hover/pressed states.
    /// </summary>
    public static ButtonElement NavItemButton(string label, string tag, string iconSymbol, bool isActive, Action onClick, string? badge = null)
    {
        var fg = isActive ? StudioTheme.AccentText : StudioTheme.TextSecondary;
        var indicator = Border(Empty())
            .Width(3)
            .Height(16)
            .CornerRadius(2)
            .Background(isActive ? StudioTheme.Accent : StudioTheme.Transparent);
        var text = TextBlock(label).FontSize(13.5).Foreground(fg);
        if (isActive)
            text = text.SemiBold();

        var left = HStack(10,
            indicator,
            Icon(iconSymbol).Foreground(fg),
            text
        );

        Element content = string.IsNullOrWhiteSpace(badge)
            ? left
            : Columns(6,
                (GridSize.Star(1), left.VAlign(VerticalAlignment.Center)),
                (GridSize.Auto, Badge(badge, isActive ? BadgeTone.Accent : BadgeTone.Neutral)));

        var button = Button(content, onClick)
            .HAlign(HorizontalAlignment.Stretch)
            .HorizontalContentAlignment(HorizontalAlignment.Stretch)
            .Padding(8, 7)
            // Composite content has no accessible name of its own, so spell it out,
            // including the selected state that is otherwise shown by color and weight.
            .AutomationName(label
                + (string.IsNullOrWhiteSpace(badge) ? "" : $", {badge}")
                + (isActive ? ", current page" : ""))
            .AutomationId($"nav-{tag}")
            .WithKey($"nav-{tag}");

        return isActive
            ? ApplyButtonStyle(
                button,
                bg: StudioTheme.AccentSoft,
                bgHover: StudioTheme.SurfaceHover,
                bgPressed: StudioTheme.SurfacePressed,
                fg: StudioTheme.AccentText,
                fgHover: StudioTheme.AccentText,
                fgPressed: StudioTheme.AccentText,
                border: StudioTheme.Transparent,
                borderHover: StudioTheme.Transparent,
                borderPressed: StudioTheme.Transparent,
                borderThickness: 0)
            : ApplyButtonStyle(
                button,
                bg: StudioTheme.Transparent,
                bgHover: StudioTheme.SurfaceHover,
                bgPressed: StudioTheme.SurfacePressed,
                fg: StudioTheme.TextSecondary,
                fgHover: StudioTheme.TextPrimary,
                fgPressed: StudioTheme.TextPrimary,
                border: StudioTheme.Transparent,
                borderHover: StudioTheme.Transparent,
                borderPressed: StudioTheme.Transparent,
                borderThickness: 0);
    }

    public static BorderElement Panel(Element child, double padding = 18) =>
        Border(child)
            .Background(StudioTheme.Surface)
            .WithBorder(StudioTheme.Border, 1)
            .CornerRadius(12)
            .Padding(padding);

    public static BorderElement ListRow(Element child, bool highlighted = false) =>
        Border(child)
            .Background(StudioTheme.Surface)
            .WithBorder(highlighted ? StudioTheme.Accent : StudioTheme.Border, 1)
            .CornerRadius(10)
            .Padding(14, 12);

    public static BorderElement Divider() =>
        Border(Empty())
            .Height(1)
            .Background(StudioTheme.Border)
            .HAlign(HorizontalAlignment.Stretch);

    public static BorderElement VerticalDivider() =>
        Border(Empty())
            .Width(1)
            .Background(StudioTheme.Border)
            .VAlign(VerticalAlignment.Stretch);

    public static BorderElement StatusDot(BadgeTone tone)
    {
        var color = tone switch
        {
            BadgeTone.Accent => StudioTheme.Accent,
            BadgeTone.Success => StudioTheme.Success,
            BadgeTone.Warning => StudioTheme.Warning,
            BadgeTone.Danger => StudioTheme.Danger,
            _ => StudioTheme.TextMuted,
        };

        return Border(Empty())
            .Width(8)
            .Height(8)
            .CornerRadius(4)
            .Background(color)
            .VAlign(VerticalAlignment.Center);
    }

    public static BorderElement Badge(string text, BadgeTone tone = BadgeTone.Neutral)
    {
        var (bg, fg) = ResolveToneColors(tone);
        return Border(TextBlock(text).FontSize(11.5).SemiBold().Foreground(fg))
            .Background(bg)
            .CornerRadius(6)
            .Padding(8, 3)
            .VAlign(VerticalAlignment.Center);
    }

    public static Element StatusBanner(string status)
    {
        if (string.IsNullOrWhiteSpace(status))
            return Empty();

        var lower = status.ToLowerInvariant();
        var tone = lower.Contains("fail") || lower.Contains("error") || lower.Contains("offline") || lower.Contains("unavailable")
            ? BadgeTone.Danger
            : lower.Contains("saved") || lower.Contains("generated") || lower.Contains("merged") || lower.Contains("exported") ||
              lower.Contains("ready") || lower.Contains("created") || lower.Contains("reviewed") || lower.Contains("loaded") ||
              lower.Contains("assigned")
                ? BadgeTone.Success
                : BadgeTone.Accent;

        var (bg, fg) = ResolveToneColors(tone);
        return Border(Columns(8,
                (GridSize.Auto, StatusDot(tone)),
                (GridSize.Star(1), TextBlock(status).FontSize(13).Foreground(fg).TextWrapping(TextWrapping.Wrap))))
            .Background(bg)
            .WithBorder(tone == BadgeTone.Danger ? StudioTheme.DangerBorder : StudioTheme.Border, 1)
            .CornerRadius(8)
            .Padding(12, 9);
    }

    public static T StudioInput<T>(this T el) where T : Element =>
        el.CornerRadius(8);

    private static ButtonElement ApplyButtonStyle(
        ButtonElement el,
        ThemeRef bg,
        ThemeRef bgHover,
        ThemeRef bgPressed,
        ThemeRef fg,
        ThemeRef fgHover,
        ThemeRef fgPressed,
        ThemeRef border,
        ThemeRef borderHover,
        ThemeRef borderPressed,
        double borderThickness) =>
        el.Background(bg)
            .Foreground(fg)
            .WithBorder(border, borderThickness)
            .FontSize(13)
            .CornerRadius(8)
            .Resources(r => r
                .Set("ButtonBackground", bg)
                .Set("ButtonBackgroundPointerOver", bgHover)
                .Set("ButtonBackgroundPressed", bgPressed)
                .Set("ButtonForeground", fg)
                .Set("ButtonForegroundPointerOver", fgHover)
                .Set("ButtonForegroundPressed", fgPressed)
                .Set("ButtonBorderBrush", border)
                .Set("ButtonBorderBrushPointerOver", borderHover)
                .Set("ButtonBorderBrushPressed", borderPressed));

    private static (ThemeRef Bg, ThemeRef Fg) ResolveToneColors(BadgeTone tone) => tone switch
    {
        BadgeTone.Accent => (StudioTheme.AccentSoft, StudioTheme.AccentText),
        BadgeTone.Success => (StudioTheme.SuccessSoft, StudioTheme.SuccessText),
        BadgeTone.Warning => (StudioTheme.WarningSoft, StudioTheme.WarningText),
        BadgeTone.Danger => (StudioTheme.DangerSoft, StudioTheme.DangerText),
        _ => (StudioTheme.BadgeBg, StudioTheme.BadgeFg),
    };
}
