using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using UNotes.Core.Settings;
using Windows.UI;

namespace UNotes.App;

/// <summary>
/// Central theme manager for the Arc x GoodNotes Light/Dark token system.
/// Syncs Window RequestedTheme, AppWindow TitleBar caption buttons, and Win2D canvas backdrop color.
/// </summary>
public static class ThemeHelper
{
    public const uint LightCanvasBackdropArgb = 0xFFE6EAF2u;
    public const uint DarkCanvasBackdropArgb = 0xFF161922u;

    public static ElementTheme ResolveElementTheme(AppThemeMode mode) => mode switch
    {
        AppThemeMode.Light => ElementTheme.Light,
        AppThemeMode.Dark => ElementTheme.Dark,
        _ => ElementTheme.Default
    };

    public static bool IsDark(FrameworkElement? element, AppThemeMode mode) => mode switch
    {
        AppThemeMode.Dark => true,
        AppThemeMode.Light => false,
        _ => element != null
            ? element.ActualTheme == ElementTheme.Dark
            : Application.Current?.RequestedTheme == ApplicationTheme.Dark
    };

    public static uint GetCanvasBackdropArgb(FrameworkElement? element, AppThemeMode mode) =>
        IsDark(element, mode) ? DarkCanvasBackdropArgb : LightCanvasBackdropArgb;

    public static void ApplyTheme(Window window, FrameworkElement root, AppThemeMode mode)
    {
        root.RequestedTheme = ResolveElementTheme(mode);
        bool dark = IsDark(root, mode);
        SyncTitleBar(window, dark);
    }

    public static void SyncTitleBar(Window window, bool dark)
    {
        try
        {
            var appWindow = window.AppWindow;
            if (appWindow == null || !AppWindowTitleBar.IsCustomizationSupported()) return;

            var tb = appWindow.TitleBar;
            if (dark)
            {
                var bg = Color.FromArgb(255, 17, 19, 26);         // #11131A
                var fg = Color.FromArgb(255, 241, 245, 249);      // #F1F5F9
                var muted = Color.FromArgb(255, 123, 136, 158);
                var hoverBg = Color.FromArgb(255, 38, 43, 59);
                var pressBg = Color.FromArgb(255, 50, 56, 76);

                tb.BackgroundColor = bg;
                tb.ForegroundColor = fg;
                tb.InactiveBackgroundColor = bg;
                tb.InactiveForegroundColor = muted;
                tb.ButtonBackgroundColor = bg;
                tb.ButtonForegroundColor = fg;
                tb.ButtonInactiveBackgroundColor = bg;
                tb.ButtonInactiveForegroundColor = muted;
                tb.ButtonHoverBackgroundColor = hoverBg;
                tb.ButtonHoverForegroundColor = fg;
                tb.ButtonPressedBackgroundColor = pressBg;
                tb.ButtonPressedForegroundColor = fg;
            }
            else
            {
                var bg = Color.FromArgb(255, 243, 245, 250);      // #F3F5FA
                var fg = Color.FromArgb(255, 15, 23, 42);         // #0F172A
                var muted = Color.FromArgb(255, 100, 116, 139);
                var hoverBg = Color.FromArgb(255, 226, 232, 240);
                var pressBg = Color.FromArgb(255, 203, 213, 225);

                tb.BackgroundColor = bg;
                tb.ForegroundColor = fg;
                tb.InactiveBackgroundColor = bg;
                tb.InactiveForegroundColor = muted;
                tb.ButtonBackgroundColor = bg;
                tb.ButtonForegroundColor = fg;
                tb.ButtonInactiveBackgroundColor = bg;
                tb.ButtonInactiveForegroundColor = muted;
                tb.ButtonHoverBackgroundColor = hoverBg;
                tb.ButtonHoverForegroundColor = fg;
                tb.ButtonPressedBackgroundColor = pressBg;
                tb.ButtonPressedForegroundColor = fg;
            }
        }
        catch
        {
            // Titlebar customization is optional on older shells
        }
    }

    public static Brush GetBrush(string key, ElementTheme theme = ElementTheme.Default)
    {
        if (Application.Current?.Resources is { } res)
        {
            string dictKey = theme switch
            {
                ElementTheme.Light => "Light",
                ElementTheme.Dark => "Dark",
                _ => Application.Current.RequestedTheme == ApplicationTheme.Dark ? "Dark" : "Light"
            };

            if (TryFindInMerged(res, dictKey, key, out var themedBrush))
                return themedBrush;

            if (res.TryGetValue(key, out var raw) && raw is Brush b)
                return b;
        }
        return new SolidColorBrush(Colors.Transparent);
    }

    public static Brush GetBrush(FrameworkElement? element, string key) =>
        GetBrush(key, element?.ActualTheme ?? ElementTheme.Default);

    public static Style? GetStyle(string key)
    {
        if (Application.Current?.Resources is { } res)
        {
            if (res.TryGetValue(key, out var raw) && raw is Style s)
                return s;
            foreach (var merged in res.MergedDictionaries)
            {
                if (merged.TryGetValue(key, out var ms) && ms is Style style)
                    return style;
            }
        }
        return null;
    }

    public static void StyleDialog(ContentDialog dialog, FrameworkElement owner)
    {
        dialog.XamlRoot = owner.XamlRoot;
        dialog.RequestedTheme = owner.ActualTheme;
        if (GetStyle("UnifiedContentDialogStyle") is { } style)
        {
            dialog.Style = style;
        }
    }

    private static bool TryFindInMerged(ResourceDictionary dict, string themeKey, string resourceKey, out Brush brush)
    {
        if (dict.ThemeDictionaries.TryGetValue(themeKey, out var tdObj) &&
            tdObj is ResourceDictionary td &&
            td.TryGetValue(resourceKey, out var val) &&
            val is Brush b)
        {
            brush = b;
            return true;
        }

        foreach (var merged in dict.MergedDictionaries)
        {
            if (TryFindInMerged(merged, themeKey, resourceKey, out brush))
                return true;
        }

        brush = default!;
        return false;
    }
}
