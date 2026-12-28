using System.Globalization;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Xunit;

namespace UNotes.Core.Tests;

/// <summary>Holds every text/surface pair in AppTheme.xaml to WCAG AA in both themes.</summary>
public sealed class ThemeContrastTests
{
    private const double Text = 4.5;
    private const double Icon = 3.0;

    private static readonly string[] Surfaces =
    [
        "AppChromeBgBrush", "AppSidebarBgBrush", "AppTabStripBgBrush", "AppSurfaceCardBrush",
        "AppSurfaceElevatedBrush", "AppSurfaceSubtleBrush", "AppFlyoutBgBrush", "AppHoverFillBrush"
    ];

    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    [InlineData("Default")]
    public void ThemeText_MeetsWcagAa(string theme)
    {
        var colors = LoadTheme(theme);
        var failures = new List<string>();

        void Check(string fg, string bg, double min)
        {
            double ratio = Contrast(colors[fg], colors[bg]);
            if (ratio < min) failures.Add($"{theme}: {fg} on {bg} is {ratio:F2}, needs {min}");
        }

        foreach (string surface in Surfaces)
        {
            foreach (string fg in new[] { "AppTextPrimaryBrush", "AppTextSecondaryBrush", "AppTextMutedBrush", "AppAccentTextBrush", "AppDangerBrush" })
                Check(fg, surface, Text);
            Check("AppStarActiveBrush", surface, Icon);
        }
        Check("AppAccentTextBrush", "AppAccentSoftBgBrush", Text);

        foreach (string state in new[] { "", "PointerOver", "Pressed" })
        {
            Check($"AccentButtonForeground{state}", $"AccentButtonBackground{state}", Text);
            Check($"ToggleButtonForegroundChecked{state}", $"ToggleButtonBackgroundChecked{state}", Text);
            Check($"ToggleSwitchKnobFillOn{state}", $"ToggleSwitchFillOn{state}", Icon);
        }

        // The UI framework paints the selected tab with TabViewItemHeaderBackground, not ...BackgroundSelected.
        Check("TabViewItemHeaderForeground", "AppTabIdleBgBrush", Text);
        Check("TabViewItemHeaderForegroundPointerOver", "TabViewItemHeaderBackgroundPointerOver", Text);
        Check("TabViewItemHeaderForegroundPressed", "TabViewItemHeaderBackgroundPressed", Text);
        Check("TabViewItemHeaderForegroundSelected", "TabViewItemHeaderBackground", Text);
        Check("TabViewItemIconForegroundSelected", "TabViewItemHeaderBackground", Text);
        Check("TabViewItemHeaderSelectedCloseButtonForeground", "TabViewItemHeaderBackground", Text);

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static Dictionary<string, string> LoadTheme(string theme, [CallerFilePath] string testFile = "")
    {
        string path = Path.Combine(Path.GetDirectoryName(testFile)!, "..", "..", "src", "UNotes.App", "Styles", "AppTheme.xaml");
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        return XDocument.Load(path).Descendants()
            .First(e => e.Name.LocalName == "ResourceDictionary" && (string?)e.Attribute(x + "Key") == theme)
            .Elements()
            .Where(e => e.Name.LocalName == "SolidColorBrush")
            .ToDictionary(e => (string)e.Attribute(x + "Key")!, e => (string)e.Attribute("Color")!);
    }

    private static double Contrast(string a, string b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double Luminance(string hex)
    {
        Assert.Matches("^#[0-9A-Fa-f]{6}$", hex);
        double Channel(int i)
        {
            double c = int.Parse(hex.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(1) + 0.7152 * Channel(3) + 0.0722 * Channel(5);
    }
}
