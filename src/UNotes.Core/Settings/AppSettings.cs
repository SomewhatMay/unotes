using System.Text.Json;
using System.Text.Json.Serialization;
using UNotes.Core.Model;
using UNotes.Core.Updates;

namespace UNotes.Core.Settings;

public enum AppThemeMode : byte
{
    System = 0,
    Light = 1,
    Dark = 2
}

public enum PenButtonAction : byte
{
    None = 0,
    Eraser = 1,
    Lasso = 2,
    Highlighter = 3,
    Pan = 4
}

public enum SidebarOpenBehavior : byte
{
    RememberLast = 0,
    AlwaysOpen = 1,
    AlwaysClosed = 2
}

public sealed class FavoritePenSlot
{
    public string Name { get; set; } = "Black Fountain 2.6";
    public StrokeTool Tool { get; set; } = StrokeTool.FountainPen;
    public uint ColorArgb { get; set; } = 0xFF1A1A2E;
    public float Width { get; set; } = 2.6f;
    public bool HighlighterSnap { get; set; }

    public FavoritePenSlot Clone() => new()
    {
        Name = Name,
        Tool = Tool,
        ColorArgb = ColorArgb,
        Width = Width,
        HighlighterSnap = HighlighterSnap
    };
}

/// <summary>
/// Locally persisted user preferences stored at %LOCALAPPDATA%\uNotes\settings.json.
/// </summary>
public sealed class AppSettings
{
    public const string AppVersion = "1.0.0-beta";
    public const int MaxFavoritePenSlots = 5;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public AppThemeMode ThemeMode { get; set; } = AppThemeMode.System;
    public bool AllowWritingOutsidePageBounds { get; set; } = false;
    public bool SingleFingerTouchScroll { get; set; } = true;
    public PenButtonAction PenButton1Action { get; set; } = PenButtonAction.Lasso;
    public PenButtonAction PenButton2Action { get; set; } = PenButtonAction.Eraser;
    public double StabilizationStrength { get; set; } = 0.35;
    public bool EnableSmartInkGestures { get; set; } = true;
    public List<FavoritePenSlot> FavoritePenSlots { get; set; } = CreateDefaultFavoritePenSlots();
    public PaperTemplate DefaultPaperTemplate { get; set; } = PaperTemplate.Ruled;
    public PaperColor DefaultPaperColor { get; set; } = PaperColor.White;
    public PageSize DefaultPageSize { get; set; } = PageSize.A4;
    public CanvasMode DefaultCanvasMode { get; set; } = CanvasMode.FixedPages;
    public bool DefaultZoomAutoAdvance { get; set; } = true;
    public bool ShowTelemetryHudByDefault { get; set; }
    public SidebarOpenBehavior SidebarOpenBehavior { get; set; } = SidebarOpenBehavior.RememberLast;
    public bool LastSidebarOpen { get; set; } = false;

    /// <summary>Null until chosen; the app then follows the channel its installed build came from.</summary>
    public UpdateChannel? UpdateChannel { get; set; }

    public static List<FavoritePenSlot> CreateDefaultFavoritePenSlots() => new()
    {
        new FavoritePenSlot
        {
            Name = "Black Fountain 2.6",
            Tool = StrokeTool.FountainPen,
            ColorArgb = 0xFF1A1A2E,
            Width = 2.6f,
            HighlighterSnap = false
        },
        new FavoritePenSlot
        {
            Name = "Blue Ball 2.2",
            Tool = StrokeTool.BallPen,
            ColorArgb = 0xFF2563EB,
            Width = 2.2f,
            HighlighterSnap = false
        },
        new FavoritePenSlot
        {
            Name = "Yellow Highlighter 16.0",
            Tool = StrokeTool.Highlighter,
            ColorArgb = 0x66FFE600,
            Width = 16.0f,
            HighlighterSnap = true
        }
    };

    /// <summary>Set by --data-dir so test builds can run against a separate library and settings file.</summary>
    public static string? DataDirectoryOverride { get; set; }

    public static string DefaultDataDirectory => DataDirectoryOverride ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "uNotes");

    public static string LegacyLocalDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "uNotes");

    public static string LibraryPath => Path.Combine(DefaultDataDirectory, "library.db");

    public static string BackupDirectory => Path.Combine(DefaultDataDirectory, "backups");

    public static string DefaultSettingsPath => Path.Combine(
        DefaultDataDirectory,
        "settings.json");

    /// <summary>
    /// One-time migration from legacy %LOCALAPPDATA%\uNotes (now reserved for the install directory)
    /// to %APPDATA%\uNotes so uninstalling/updating never touches user notebooks or settings.
    /// </summary>
    public static void MigrateLegacyDataIfNeeded()
    {
        if (DataDirectoryOverride != null) return;
        try
        {
            Directory.CreateDirectory(DefaultDataDirectory);
            string[] files = ["library.db", "library.db-wal", "library.db-shm", "settings.json"];
            foreach (string name in files)
            {
                string oldPath = Path.Combine(LegacyLocalDataDirectory, name);
                string newPath = Path.Combine(DefaultDataDirectory, name);
                if (File.Exists(oldPath) && !File.Exists(newPath))
                {
                    File.Copy(oldPath, newPath, overwrite: false);
                }
            }
        }
        catch
        {
            // Best-effort migration; do not block startup.
        }
    }

    public static AppSettings Load(string? path = null)
    {
        string target = string.IsNullOrWhiteSpace(path) ? DefaultSettingsPath : path;
        try
        {
            if (!File.Exists(target))
                return new AppSettings();

            string json = File.ReadAllText(target);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (loaded == null)
                return new AppSettings();

            loaded.StabilizationStrength = Math.Clamp(loaded.StabilizationStrength, 0.0, 1.0);
            loaded.NormalizeFavoritePenSlots();
            return loaded;
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void Save(string? path = null)
    {
        string target = string.IsNullOrWhiteSpace(path) ? DefaultSettingsPath : path;
        StabilizationStrength = Math.Clamp(StabilizationStrength, 0.0, 1.0);
        NormalizeFavoritePenSlots();
        string? dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        string json = JsonSerializer.Serialize(this, JsonOptions);
        File.WriteAllText(target, json);
    }

    public void NormalizeFavoritePenSlots()
    {
        if (FavoritePenSlots == null || FavoritePenSlots.Count == 0)
        {
            FavoritePenSlots = CreateDefaultFavoritePenSlots();
            return;
        }
        if (FavoritePenSlots.Count > MaxFavoritePenSlots)
        {
            FavoritePenSlots.RemoveRange(MaxFavoritePenSlots, FavoritePenSlots.Count - MaxFavoritePenSlots);
        }
        for (int i = 0; i < FavoritePenSlots.Count; i++)
        {
            FavoritePenSlots[i].Width = Math.Clamp(FavoritePenSlots[i].Width, 0.5f, 40.0f);
            if (string.IsNullOrWhiteSpace(FavoritePenSlots[i].Name))
            {
                FavoritePenSlots[i].Name = $"{FavoritePenSlots[i].Tool} {FavoritePenSlots[i].Width:F1}";
            }
        }
    }

    public (double MinCutoff, double Beta, bool Enabled) GetStabilizerParams()
    {
        double s = Math.Clamp(StabilizationStrength, 0.0, 1.0);
        if (s <= 0.005)
        {
            return (1000.0, 1.0, false);
        }
        double minCutoff = 40.0 * Math.Pow(3.0 / 40.0, s);
        double beta = 0.15 * Math.Pow(0.015 / 0.15, s);
        return (minCutoff, beta, true);
    }

    public AppSettings Clone() => new()
    {
        ThemeMode = ThemeMode,
        AllowWritingOutsidePageBounds = AllowWritingOutsidePageBounds,
        SingleFingerTouchScroll = SingleFingerTouchScroll,
        PenButton1Action = PenButton1Action,
        PenButton2Action = PenButton2Action,
        StabilizationStrength = StabilizationStrength,
        EnableSmartInkGestures = EnableSmartInkGestures,
        FavoritePenSlots = (FavoritePenSlots ?? CreateDefaultFavoritePenSlots()).Select(s => s.Clone()).ToList(),
        DefaultPaperTemplate = DefaultPaperTemplate,
        DefaultPaperColor = DefaultPaperColor,
        DefaultPageSize = DefaultPageSize,
        DefaultCanvasMode = DefaultCanvasMode,
        DefaultZoomAutoAdvance = DefaultZoomAutoAdvance,
        ShowTelemetryHudByDefault = ShowTelemetryHudByDefault,
        SidebarOpenBehavior = SidebarOpenBehavior,
        LastSidebarOpen = LastSidebarOpen,
        UpdateChannel = UpdateChannel
    };
}
