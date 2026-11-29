using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;

// Fluent's normal palettes do not implement the OS high-contrast preference.
// Override the named resources consumed by our controls, keeping their original
// templates, automation peers and keyboard behavior intact.
internal static class UiContrast
{
    static ResourceDictionary? active;
    static Styles? contrastStyles;
    public static string Current { get; private set; } = "normal";

    public static void Initialize(Application app, string? testPalette)
    {
        var settings = app.PlatformSettings;
        void Apply(PlatformColorValues colors)
        {
            Dispatcher.UIThread.VerifyAccess();
            if (active is not null)
            {
                app.Resources.MergedDictionaries.Remove(active);
            }
            active = null;
            if (contrastStyles is not null)
            {
                app.Styles.Remove(contrastStyles);
            }
            contrastStyles = null;
            Current = "normal";
            if (testPalette is null && colors.ContrastPreference != ColorContrastPreference.High)
            {
                return;
            }

            var dark =
                testPalette == "dark"
                || (testPalette is null && colors.ThemeVariant == PlatformThemeVariant.Dark);
            var palette = Palette.Create(dark, testPalette is null);
            active = Resources(palette);
            app.Resources.MergedDictionaries.Add(active);
            var selectionStyle = new Style(x => x.OfType<TextBox>())
            {
                Setters =
                {
                    new Setter(
                        TextBox.SelectionForegroundBrushProperty,
                        new SolidColorBrush(palette.SelectedText)
                    ),
                },
            };
            // Expanded scrollbars reserve space instead of covering field edges.
            contrastStyles = new Styles
            {
                selectionStyle,
                new Style(x => x.OfType<ScrollViewer>())
                {
                    Setters = { new Setter(ScrollViewer.AllowAutoHideProperty, false) },
                },
            };
            app.Styles.Add(contrastStyles);
            Current = dark ? "high-contrast-dark" : "high-contrast-light";
            // Test-only overrides also pin the underlying template variant. Real
            // windows continue following their OS light/dark preference.
            if (testPalette is not null)
            {
                app.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            }
        }

        Apply(settings?.GetColorValues() ?? new PlatformColorValues());
        if (settings is not null && testPalette is null)
        {
            settings.ColorValuesChanged += (_, colors) =>
                Dispatcher.UIThread.Post(() => Apply(colors));
        }
    }

    internal sealed record Palette(
        Color Background,
        Color Foreground,
        Color Highlight,
        Color SelectedText,
        Color Disabled
    )
    {
        public static Palette Create(bool dark, bool useSystem)
        {
            if (useSystem && OperatingSystem.IsWindows())
            {
                // Respect the user's actual Windows contrast colors, including
                // customized schemes, instead of guessing from a scheme name.
                return new(
                    SystemColor(SystemColorIndex.Window),
                    SystemColor(SystemColorIndex.WindowText),
                    SystemColor(SystemColorIndex.Highlight),
                    SystemColor(SystemColorIndex.HighlightText),
                    SystemColor(SystemColorIndex.GrayText)
                );
            }
            return dark
                ? new(
                    Colors.Black,
                    Colors.White,
                    Color.Parse("#FFFF00"),
                    Colors.Black,
                    Color.Parse("#BFBFBF")
                )
                : new(
                    Colors.White,
                    Colors.Black,
                    Color.Parse("#000080"),
                    Colors.White,
                    Color.Parse("#595959")
                );
        }

        enum SystemColorIndex
        {
            Window = 5,
            WindowText = 8,
            Highlight = 13,
            HighlightText = 14,
            GrayText = 17,
        }

        static Color SystemColor(SystemColorIndex index)
        {
            var value = GetSysColor((int)index);
            return Color.FromRgb((byte)value, (byte)(value >> 8), (byte)(value >> 16));
        }

        [DllImport("user32.dll", ExactSpelling = true)]
        static extern uint GetSysColor(int index);
    }

    static ResourceDictionary Resources(Palette p)
    {
        var resources = new ResourceDictionary();
        void Set(Color color, params string[] keys)
        {
            var brush = new SolidColorBrush(color);
            foreach (var key in keys)
            {
                resources[key] = brush;
            }
        }
        void Surface(string prefix, string suffix, bool selected = false, bool disabled = false)
        {
            Set(selected ? p.Highlight : p.Background, prefix + "Background" + suffix);
            Set(
                disabled ? p.Disabled
                    : selected ? p.SelectedText
                    : p.Foreground,
                prefix + "Foreground" + suffix
            );
            Set(disabled ? p.Disabled : p.Foreground, prefix + "BorderBrush" + suffix);
        }

        Set(
            p.Background,
            "SystemRegionBrush",
            "SystemControlBackgroundAltHighBrush",
            "SystemControlBackgroundBaseLowBrush",
            "SystemControlFocusVisualSecondaryBrush",
            "TabControlBackground",
            "ExpanderContentBackground",
            "ComboBoxDropDownBackground",
            "ScrollViewerScrollBarsSeparatorBackground",
            "ToolTipBackground"
        );
        Set(
            p.Foreground,
            "SystemControlForegroundBaseHighBrush",
            "SystemControlForegroundBaseMediumBrush",
            "SystemControlFocusVisualPrimaryBrush",
            "SystemControlErrorTextForegroundBrush",
            "ExpanderContentBorderBrush",
            "ComboBoxDropDownBorderBrush",
            "TextControlPlaceholderForeground",
            "ComboBoxPlaceHolderForeground",
            "ToolTipForeground",
            "ToolTipBorderBrush"
        );
        Set(
            p.Highlight,
            "SystemControlHighlightAccentBrush",
            "SystemControlHighlightTransparentBrush",
            "SystemControlRevealFocusVisualBrush",
            "TextControlSelectionHighlightColor"
        );

        foreach (var state in new[] { "", "PointerOver", "Pressed", "Disabled" })
        {
            var disabled = state == "Disabled";
            var hot = state is "PointerOver" or "Pressed";
            Surface("Button", state, hot && !disabled, disabled);
            Surface("AccentButton", state, !disabled, disabled);
            Surface("TextControlButton", state, hot, disabled);
            Surface("TextControl", state, false, disabled);
            Surface("ComboBox", state, false, disabled);
            Set(disabled ? p.Disabled : p.Foreground, "ComboBoxDropDownGlyphForeground" + state);
            foreach (var prefix in new[] { "ExpanderHeader", "ExpanderChevron" })
            {
                Surface(prefix, state, hot, disabled);
            }
            Surface("ScrollBarButton", state, hot, disabled);
            Set(
                disabled ? p.Disabled
                    : hot ? p.Highlight
                    : p.Foreground,
                "ScrollBarThumbFill" + state
            );
            Set(
                disabled ? p.Disabled
                    : hot ? p.SelectedText
                    : p.Foreground,
                "ScrollBarButtonArrowForeground" + state
            );

            foreach (var selection in new[] { "Unchecked", "Checked", "Indeterminate" })
            {
                var suffix = selection + state;
                var selected = selection != "Unchecked";
                Surface("CheckBox", suffix, false, disabled);
                Set(disabled ? p.Disabled : p.Foreground, "CheckBoxCheckBackgroundStroke" + suffix);
                Set(
                    selected && !disabled ? p.Highlight : p.Background,
                    "CheckBoxCheckBackgroundFill" + suffix
                );
                Set(
                    disabled ? p.Disabled
                        : selected ? p.SelectedText
                        : p.Foreground,
                    "CheckBoxCheckGlyphForeground" + suffix
                );
            }

            Surface("ComboBoxItem", state, hot, disabled);
            Surface("ComboBoxItem", "Selected" + state, !disabled, disabled);
        }
        Surface("TextControl", "Focused");
        Set(p.Highlight, "TextControlBorderBrushFocused");
        Set(
            p.Background,
            "ComboBoxBackgroundUnfocused",
            "ScrollBarBackground",
            "ScrollBarTrackFill",
            "ScrollBarTrackFillPointerOver",
            "ScrollBarBackgroundPointerOver"
        );
        Set(
            p.Foreground,
            "ComboBoxForegroundFocused",
            "ComboBoxForegroundFocusedPressed",
            "ComboBoxDropDownGlyphForegroundFocused",
            "ComboBoxDropDownGlyphForegroundFocusedPressed",
            "ComboBoxPlaceHolderForegroundFocusedPressed",
            "ComboBoxBackgroundBorderBrushUnfocused",
            "ScrollBarForeground",
            "ScrollBarBorderBrush",
            "ScrollBarTrackStroke",
            "ScrollBarPanningThumbBackground",
            "ScrollBarThumbBackgroundColor",
            "ScrollBarTrackStrokePointerOver"
        );
        Set(p.Highlight, "ComboBoxBackgroundBorderBrushFocused");
        foreach (var state in new[] { "", "PointerOver", "Pressed" })
        {
            Surface("TabItemHeader", "Unselected" + state);
            Surface("TabItemHeader", "Selected" + state, true);
        }
        Surface("TabItemHeader", "Disabled", false, true);
        Set(p.SelectedText, "TabItemHeaderSelectedPipeFill");
        return resources;
    }
}
