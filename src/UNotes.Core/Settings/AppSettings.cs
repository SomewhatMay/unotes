using System.Text.Json;
using System.Text.Json.Serialization;
using UNotes.Core.Model;

namespace UNotes.Core.Settings;

public enum PenButtonAction : byte
{
    None = 0,
    Eraser = 1,
    Lasso = 2,
    Highlighter = 3,
    Pan = 4
}

/// <summary>
/// Locally persisted user preferences stored at %LOCALAPPDATA%\uNotes\settings.json.
/// </summary>
public sealed class AppSettings
{
    public const string AppVersion = "1.0.0-beta";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public PenButtonAction PenButton1Action { get; set; } = PenButtonAction.Eraser;
    public PenButtonAction PenButton2Action { get; set; } = PenButtonAction.Lasso;
    public double StabilizationStrength { get; set; } = 0.35;
    public PaperTemplate DefaultPaperTemplate { get; set; } = PaperTemplate.Ruled;
    public PaperColor DefaultPaperColor { get; set; } = PaperColor.White;
    public PageSize DefaultPageSize { get; set; } = PageSize.A4;
    public CanvasMode DefaultCanvasMode { get; set; } = CanvasMode.FixedPages;
    public bool DefaultZoomAutoAdvance { get; set; } = true;
    public bool ShowTelemetryHudByDefault { get; set; }

    public static string DefaultSettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "uNotes",
        "settings.json");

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
        string? dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        string json = JsonSerializer.Serialize(this, JsonOptions);
        File.WriteAllText(target, json);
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
        PenButton1Action = PenButton1Action,
        PenButton2Action = PenButton2Action,
        StabilizationStrength = StabilizationStrength,
        DefaultPaperTemplate = DefaultPaperTemplate,
        DefaultPaperColor = DefaultPaperColor,
        DefaultPageSize = DefaultPageSize,
        DefaultCanvasMode = DefaultCanvasMode,
        DefaultZoomAutoAdvance = DefaultZoomAutoAdvance,
        ShowTelemetryHudByDefault = ShowTelemetryHudByDefault
    };
}
