using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using UNotes.App.Services;
using UNotes.Core.Model;
using UNotes.Core.Settings;
using UNotes.Core.Updates;
using Velopack;

namespace UNotes.App.Views;

public sealed partial class SettingsDialog : ContentDialog
{
    private static readonly AppThemeMode[] ThemeModes = Enum.GetValues<AppThemeMode>();
    private static readonly PenButtonAction[] PenActions = Enum.GetValues<PenButtonAction>();
    private static readonly PaperTemplate[] PaperTemplates = Enum.GetValues<PaperTemplate>();
    private static readonly PaperColor[] PaperColors = Enum.GetValues<PaperColor>();
    private static readonly PageSize[] PageSizes = Enum.GetValues<PageSize>();
    private static readonly SidebarOpenBehavior[] SidebarBehaviors = Enum.GetValues<SidebarOpenBehavior>();

    private readonly AppSettings _workingCopy;
    private static readonly UpdateChannel[] Channels = Enum.GetValues<UpdateChannel>();
    private UpdateInfo? _pendingUpdate;
    private bool _channelReady;
    private int _checkGeneration;

    private UpdateChannel SelectedChannel => Channels[Math.Clamp(CmbUpdateChannel.SelectedIndex, 0, Channels.Length - 1)];

    public AppSettings ResultSettings => _workingCopy;

    public SettingsDialog(AppSettings current)
    {
        _workingCopy = current.Clone();
        InitializeComponent();

        TxtAppVersion.Text = $"v{AppUpdateService.CurrentVersionDisplay}";
        _pendingUpdate = AppUpdateService.CachedUpdate;
        if (_pendingUpdate != null)
        {
            string ver = _pendingUpdate.TargetFullRelease.Version.ToString();
            BtnCheckUpdates.Content = AppUpdateService.DescribeAction(_pendingUpdate);
            TxtUpdateStatus.Text = $"Update v{ver} is ready to install.";
            TxtUpdateStatus.Visibility = Visibility.Visible;
        }

        foreach (var channel in Channels)
        {
            CmbUpdateChannel.Items.Add(channel switch
            {
                UpdateChannel.Beta => "Beta (Early access)",
                UpdateChannel.Nightly => "Nightly (Latest changes)",
                _ => "Stable (Recommended)"
            });
        }
        CmbUpdateChannel.SelectedIndex = Array.IndexOf(Channels, current.UpdateChannel ?? AppUpdateService.BuildChannel);
        UpdateChannelHint();
        _channelReady = true;

        foreach (var tm in ThemeModes)
        {
            string label = tm switch
            {
                AppThemeMode.System => "System",
                AppThemeMode.Light => "Light",
                AppThemeMode.Dark => "Dark",
                _ => tm.ToString()
            };
            CmbThemeMode.Items.Add(label);
        }

        foreach (var act in PenActions)
        {
            string label = act switch
            {
                PenButtonAction.None => "None (Disabled)",
                PenButtonAction.Eraser => "Eraser (Hold to Erase)",
                PenButtonAction.Lasso => "Temporary Lasso (Hold to Select)",
                PenButtonAction.Highlighter => "Temporary Highlighter",
                PenButtonAction.Pan => "Pan Canvas",
                _ => act.ToString()
            };
            CmbPenButton1.Items.Add(label);
            CmbPenButton2.Items.Add(label);
        }

        foreach (var tpl in PaperTemplates)
        {
            CmbDefaultTemplate.Items.Add(tpl.GetDisplayName());
        }

        foreach (var pc in PaperColors) CmbDefaultPaperColor.Items.Add(pc.ToString());
        foreach (var ps in PageSizes) CmbDefaultPageSize.Items.Add(ps.ToString());

        CmbDefaultCanvasMode.Items.Add("Fixed Pages");
        CmbDefaultCanvasMode.Items.Add("Infinite Canvas");

        foreach (var sb in SidebarBehaviors)
        {
            CmbSidebarOpenBehavior.Items.Add(sb switch
            {
                SidebarOpenBehavior.AlwaysOpen => "Always open",
                SidebarOpenBehavior.AlwaysClosed => "Always closed",
                _ => "Remember last state"
            });
        }

        ApplySettingsToControls(_workingCopy);

        PrimaryButtonClick += OnPrimaryButtonClick;
    }

    private void ApplySettingsToControls(AppSettings settings)
    {
        CmbThemeMode.SelectedIndex = Math.Max(0, Array.IndexOf(ThemeModes, settings.ThemeMode));
        TglSingleFingerTouchScroll.IsOn = settings.SingleFingerTouchScroll;
        TglAllowOutsidePageBounds.IsOn = settings.AllowWritingOutsidePageBounds;
        CmbPenButton1.SelectedIndex = Math.Max(0, Array.IndexOf(PenActions, settings.PenButton1Action));
        CmbPenButton2.SelectedIndex = Math.Max(0, Array.IndexOf(PenActions, settings.PenButton2Action));
        SldStabilization.Value = Math.Round(settings.StabilizationStrength * 100.0);
        UpdateStabilizationLabel(SldStabilization.Value);
        TglSmartInkGestures.IsOn = settings.EnableSmartInkGestures;
        CmbDefaultTemplate.SelectedIndex = Math.Max(0, Array.IndexOf(PaperTemplates, settings.DefaultPaperTemplate));
        CmbDefaultPaperColor.SelectedIndex = Math.Max(0, Array.IndexOf(PaperColors, settings.DefaultPaperColor));
        CmbDefaultPageSize.SelectedIndex = Math.Max(0, Array.IndexOf(PageSizes, settings.DefaultPageSize));
        CmbDefaultCanvasMode.SelectedIndex = settings.DefaultCanvasMode == CanvasMode.InfiniteCanvas ? 1 : 0;
        CmbSidebarOpenBehavior.SelectedIndex = Math.Max(0, Array.IndexOf(SidebarBehaviors, settings.SidebarOpenBehavior));
        TglDefaultZoomAutoAdvance.IsOn = settings.DefaultZoomAutoAdvance;
        TglShowTelemetryByDefault.IsOn = settings.ShowTelemetryHudByDefault;
    }

    private void OnResetAllSettingsClick(object sender, RoutedEventArgs e)
    {
        var defaults = new AppSettings();
        _workingCopy.ThemeMode = defaults.ThemeMode;
        _workingCopy.SingleFingerTouchScroll = defaults.SingleFingerTouchScroll;
        _workingCopy.AllowWritingOutsidePageBounds = defaults.AllowWritingOutsidePageBounds;
        _workingCopy.PenButton1Action = defaults.PenButton1Action;
        _workingCopy.PenButton2Action = defaults.PenButton2Action;
        _workingCopy.StabilizationStrength = defaults.StabilizationStrength;
        _workingCopy.EnableSmartInkGestures = defaults.EnableSmartInkGestures;
        _workingCopy.FavoritePenSlots = defaults.FavoritePenSlots.Select(s => s.Clone()).ToList();
        _workingCopy.DefaultPaperTemplate = defaults.DefaultPaperTemplate;
        _workingCopy.DefaultPaperColor = defaults.DefaultPaperColor;
        _workingCopy.DefaultPageSize = defaults.DefaultPageSize;
        _workingCopy.DefaultCanvasMode = defaults.DefaultCanvasMode;
        _workingCopy.DefaultZoomAutoAdvance = defaults.DefaultZoomAutoAdvance;
        _workingCopy.ShowTelemetryHudByDefault = defaults.ShowTelemetryHudByDefault;
        _workingCopy.SidebarOpenBehavior = defaults.SidebarOpenBehavior;
        _workingCopy.LastSidebarOpen = defaults.LastSidebarOpen;

        ApplySettingsToControls(_workingCopy);
    }

    private void OnStabilizationSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        UpdateStabilizationLabel(e.NewValue);
    }

    private void UpdateStabilizationLabel(double pct)
    {
        if (TxtStabilizationValue == null) return;
        string tier = pct <= 2 ? "Off"
            : pct <= 35 ? "Low"
            : pct <= 70 ? "Medium"
            : "High";
        TxtStabilizationValue.Text = $"{(int)Math.Round(pct)}% ({tier})";
    }

    private async void OnCheckUpdatesClick(object sender, RoutedEventArgs e)
    {
        BtnCheckUpdates.IsEnabled = false;
        TxtUpdateStatus.Visibility = Visibility.Visible;

        try
        {
            if (_pendingUpdate != null)
            {
                string ver = _pendingUpdate.TargetFullRelease.Version.ToString();
                CmbUpdateChannel.IsEnabled = false;
                PersistSelectedChannel();
                TxtUpdateStatus.Text = $"Downloading v{ver}...";
                await AppUpdateService.DownloadAndRestartAsync(_pendingUpdate, pct =>
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        TxtUpdateStatus.Text = $"Downloading v{ver}... {pct}%";
                    });
                });
                return;
            }

            await CheckSelectedChannelAsync();
        }
        catch (Exception ex)
        {
            TxtUpdateStatus.Text = $"Update failed: {ex.Message}";
        }
        finally
        {
            BtnCheckUpdates.IsEnabled = true;
            CmbUpdateChannel.IsEnabled = true;
        }
    }

    private void UpdateChannelHint() => TxtChannelHint.Text = SelectedChannel switch
    {
        UpdateChannel.Beta => "Finished features, still being tested. Your library is backed up before each install.",
        UpdateChannel.Nightly => "Built automatically from the newest code and may break. Your library is backed up before each install.",
        _ => "Tested releases only."
    };

    private async void OnUpdateChannelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_channelReady) return;
        UpdateChannelHint();
        await CheckSelectedChannelAsync();
    }

    private async Task CheckSelectedChannelAsync()
    {
        int generation = ++_checkGeneration;
        _pendingUpdate = null;
        BtnCheckUpdates.Content = "Check for Updates";
        TxtUpdateStatus.Visibility = Visibility.Visible;
        TxtUpdateStatus.Text = "Checking for updates...";

        var result = await AppUpdateService.CheckForUpdatesAsync(SelectedChannel);
        if (generation != _checkGeneration) return; // A newer channel choice superseded this check.

        TxtUpdateStatus.Text = result.StatusMessage;
        if (result.UpdateInfo != null)
        {
            _pendingUpdate = result.UpdateInfo;
            BtnCheckUpdates.Content = AppUpdateService.DescribeAction(result.UpdateInfo);
        }
    }

    /// <summary>Installing restarts the app without Save, so the channel is stored on its own first.</summary>
    private void PersistSelectedChannel()
    {
        var saved = AppSettings.Load();
        saved.UpdateChannel = SelectedChannel;
        saved.Save();
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        _workingCopy.UpdateChannel = SelectedChannel;
        _workingCopy.ThemeMode = ThemeModes[Math.Clamp(CmbThemeMode.SelectedIndex, 0, ThemeModes.Length - 1)];
        _workingCopy.SingleFingerTouchScroll = TglSingleFingerTouchScroll.IsOn;
        _workingCopy.AllowWritingOutsidePageBounds = TglAllowOutsidePageBounds.IsOn;
        _workingCopy.PenButton1Action = PenActions[Math.Clamp(CmbPenButton1.SelectedIndex, 0, PenActions.Length - 1)];
        _workingCopy.PenButton2Action = PenActions[Math.Clamp(CmbPenButton2.SelectedIndex, 0, PenActions.Length - 1)];
        _workingCopy.StabilizationStrength = Math.Clamp(SldStabilization.Value / 100.0, 0.0, 1.0);
        _workingCopy.EnableSmartInkGestures = TglSmartInkGestures.IsOn;
        _workingCopy.DefaultPaperTemplate = PaperTemplates[Math.Clamp(CmbDefaultTemplate.SelectedIndex, 0, PaperTemplates.Length - 1)];
        _workingCopy.DefaultPaperColor = PaperColors[Math.Clamp(CmbDefaultPaperColor.SelectedIndex, 0, PaperColors.Length - 1)];
        _workingCopy.DefaultPageSize = PageSizes[Math.Clamp(CmbDefaultPageSize.SelectedIndex, 0, PageSizes.Length - 1)];
        _workingCopy.DefaultCanvasMode = CmbDefaultCanvasMode.SelectedIndex == 1 ? CanvasMode.InfiniteCanvas : CanvasMode.FixedPages;
        _workingCopy.SidebarOpenBehavior = SidebarBehaviors[Math.Clamp(CmbSidebarOpenBehavior.SelectedIndex, 0, SidebarBehaviors.Length - 1)];
        _workingCopy.DefaultZoomAutoAdvance = TglDefaultZoomAutoAdvance.IsOn;
        _workingCopy.ShowTelemetryHudByDefault = TglShowTelemetryByDefault.IsOn;
    }
}
