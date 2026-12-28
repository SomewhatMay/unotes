using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using UNotes.Core.Settings;
using Windows.UI;

namespace UNotes.App;

/// <summary>
/// Central theme manager for the Light/Dark/System token system.
/// Syncs Window RequestedTheme, AppWindow TitleBar caption buttons, and canvas backdrop color.
/// </summary>
public static class ThemeHelper
{
    public const uint LightCanvasBackdropArgb = 0xFFE6EEF6u;
    public const uint DarkCanvasBackdropArgb = 0xFF141C26u;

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

    /// <summary>
    /// A fully transparent version of a theme brush. Fade to this instead of Colors.Transparent, which is
    /// transparent <i>white</i> and makes dark surfaces flash light halfway through.
    /// </summary>
    public static SolidColorBrush GetClearBrush(FrameworkElement element, string key)
    {
        var c = ((SolidColorBrush)GetBrush(element, key)).Color;
        return new SolidColorBrush(Color.FromArgb(0, c.R, c.G, c.B));
    }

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
                var fg = Color.FromArgb(255, 238, 243, 248);      // #EEF3F8
                var muted = Color.FromArgb(255, 150, 166, 188);   // #96A6BC
                var hoverBg = Color.FromArgb(255, 42, 58, 78);    // #2A3A4E
                var pressBg = Color.FromArgb(255, 50, 69, 93);    // #32455D

                tb.BackgroundColor = Colors.Transparent;
                tb.ForegroundColor = fg;
                tb.InactiveBackgroundColor = Colors.Transparent;
                tb.InactiveForegroundColor = muted;
                tb.ButtonBackgroundColor = Colors.Transparent;
                tb.ButtonForegroundColor = fg;
                tb.ButtonInactiveBackgroundColor = Colors.Transparent;
                tb.ButtonInactiveForegroundColor = muted;
                tb.ButtonHoverBackgroundColor = hoverBg;
                tb.ButtonHoverForegroundColor = fg;
                tb.ButtonPressedBackgroundColor = pressBg;
                tb.ButtonPressedForegroundColor = fg;
            }
            else
            {
                var fg = Color.FromArgb(255, 21, 34, 50);         // #152232
                var muted = Color.FromArgb(255, 88, 107, 127);    // #586B7F
                var hoverBg = Color.FromArgb(255, 226, 236, 245); // #E2ECF5
                var pressBg = Color.FromArgb(255, 214, 228, 240); // #D6E4F0

                tb.BackgroundColor = Colors.Transparent;
                tb.ForegroundColor = fg;
                tb.InactiveBackgroundColor = Colors.Transparent;
                tb.InactiveForegroundColor = muted;
                tb.ButtonBackgroundColor = Colors.Transparent;
                tb.ButtonForegroundColor = fg;
                tb.ButtonInactiveBackgroundColor = Colors.Transparent;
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
