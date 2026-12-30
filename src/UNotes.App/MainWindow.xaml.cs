using System.Numerics;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using UNotes.App.Views;
using UNotes.Core.Benchmarks;
using UNotes.Core.Model;
using UNotes.Core.Settings;
using UNotes.Core.Updates;
using UNotes.App.Services;
using UNotes.Core.Storage;
using Windows.System;
using Windows.UI;

namespace UNotes.App;

public sealed partial class MainWindow : Window
{
    private readonly AppLaunchOptions _options;
    private SqliteStore _store;
    private readonly string? _ephemeralDbPath;
    private readonly Dictionary<Guid, TabViewItem> _openTabs = new();
    private readonly Dictionary<Guid, TabViewItem> _splitTabs = new();
    private bool _isDraggingSplitter;
    private bool _isHoveringSplitter;
    private bool _isFullScreen;
    private bool _splitViewReady;
    private double _lastTitleBarLeftInset = -1;
    private double _lastTitleBarRightInset = -1;
    private bool? _lastTitleBarSplitOpen;
    private AppSettings _settings;
    private AppThemeMode? _themeOverride;
    private bool _diagnosticsStarted;
    private bool _hasActivated = HiddenWindow.Requested; // a hidden window is never activated
    private bool _hasLibraryLoaded;
    private readonly TaskCompletionSource<double> _launchReadyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private bool IsAutomatedDiagnosticsLaunch =>
        _options.Benchmark ||
        _options.Stress10k ||
        _options.SimulateDeviceLost ||
        _options.SwiftnessBench ||
        _options.InkPerfBench ||
        !string.IsNullOrWhiteSpace(_options.DiagnosticsOutPath) ||
        _options.ExitAfterDiagnostics;

    public MainWindow(AppLaunchOptions options)
    {
        _options = options;
        InitializeComponent();

        try
        {
            AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "unotes.ico"));
        }
        catch { }

        // Continuous title bar merged with the TabView tab strip
        ExtendsContentIntoTitleBar = true;
        try
        {
            if (AppWindowTitleBar.IsCustomizationSupported())
            {
                AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Standard;
            }
        }
        catch { }
        SetTitleBar(AppTitleBarDragRegion);

        if (IsAutomatedDiagnosticsLaunch)
        {
            _ephemeralDbPath = Path.Combine(Path.GetTempPath(), $"unotes-diag-{Guid.NewGuid():N}.db");
            _store = new SqliteStore(_ephemeralDbPath, synchronousFull: false);
        }
        else
        {
            AppSettings.MigrateLegacyDataIfNeeded();
            _store = new SqliteStore(AppSettings.LibraryPath, synchronousFull: true);
        }

        _settings = IsAutomatedDiagnosticsLaunch ? new AppSettings() : AppSettings.Load();
        if (_settings.UpdateChannel == null && AppUpdateService.BuildChannel != UpdateChannel.Stable && !IsAutomatedDiagnosticsLaunch)
        {
            // Installed from a pre-release Setup.exe: stay on that channel once a stable build supersedes it.
            _settings.UpdateChannel = AppUpdateService.BuildChannel;
            _settings.Save();
        }
        _themeOverride = _options.ThemeOverride;
        ApplyCurrentTheme();
        RootSplitGrid.ActualThemeChanged += (_, _) =>
        {
            ThemeHelper.SyncTitleBar(this, ThemeHelper.IsDark(RootSplitGrid, EffectiveThemeMode));
            PushCanvasBackdropToAllWorkspaces();
            UpdateSplitterVisuals();
            if (IsSplitViewVisible) RefreshSplitChooserList();
        };
        RootSplitGrid.Loaded += (_, _) => UpdateTitleBarInsets();
        RootSplitGrid.SizeChanged += (_, _) => UpdateTitleBarInsets();

        LibraryViewControl.Initialize(_store, this, _settings);
        LibraryViewControl.Loaded += OnLibraryViewFirstLoaded;
        LibraryViewControl.OpenNotebookRequested += OpenNotebookInTab;
        LibraryViewControl.OpenNotebookAtPageRequested += OpenNotebookInTabAtPage;
        LibraryViewControl.NotebookTrashed += CloseTabIfOpen;
        LibraryViewControl.SettingsRequested += OpenSettingsDialogAsync;

        MainTabView.Loaded += (_, _) => StyleTabStrip(MainTabView);
        MainTabView.Loaded += OnMainTabViewLoaded;
        MainTabView.BringIntoViewRequested += (_, e) => e.Handled = true;
        Activated += OnWindowActivated;
        Closed += OnWindowClosed;

        Content.KeyDown += OnKeyDown;
        Content.KeyUp += OnKeyUp;
    }

    public UpdateChannel SelectedUpdateChannel => _settings.UpdateChannel ?? AppUpdateService.BuildChannel;

    private AppThemeMode EffectiveThemeMode => _themeOverride ?? _settings.ThemeMode;

    private void ApplyCurrentTheme()
    {
        ThemeHelper.ApplyTheme(this, RootSplitGrid, EffectiveThemeMode);
        PushCanvasBackdropToAllWorkspaces();
    }

    private void PushCanvasBackdropToAllWorkspaces()
    {
        uint argb = ThemeHelper.GetCanvasBackdropArgb(RootSplitGrid, EffectiveThemeMode);
        foreach (var tab in _openTabs.Values)
        {
            if (tab.Content is WorkspaceView ws) ws.ApplyCanvasBackdropColor(argb);
        }
        foreach (var tab in _splitTabs.Values)
        {
            if (tab.Content is WorkspaceView ws) ws.ApplyCanvasBackdropColor(argb);
        }
    }

    private async void OnMainTabViewLoaded(object sender, RoutedEventArgs e)
    {
        if (_diagnosticsStarted) return;

        if (_options.SwiftnessBench)
        {
            _diagnosticsStarted = true;
            await RunSwiftnessBenchAsync();
            Close();
            return;
        }

        if (_options.InkPerfBench)
        {
            _diagnosticsStarted = true;
            await RunInkPerfBenchAsync();
            Close();
            return;
        }

        if (IsAutomatedDiagnosticsLaunch || !string.IsNullOrWhiteSpace(_options.OpenPdfPath))
        {
            _diagnosticsStarted = true;
            try
            {
                await _launchReadyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException) { }
            await WaitForUiIdleAsync();

            var doc = _store.CreateNotebook(new NotebookModel
            {
                Title = "Workspace Benchmark",
                PaperTemplate = PaperTemplate.Ruled,
                PaperColor = PaperColor.White,
                CanvasMode = CanvasMode.FixedPages,
                PdfPath = _options.OpenPdfPath
            }, initialPageCount: 1);

            var workspace = OpenNotebookInTabAndReturn(doc.Id, showHudByDefault: true);

            if (IsAutomatedDiagnosticsLaunch)
            {
                // Give TabView content one tick to load and attach VisualTree
                await Task.Delay(120);
                await workspace.RunAutomatedDiagnosticsAsync(_options);
                if (_options.ExitAfterDiagnostics)
                {
                    Close();
                }
            }
        }
    }

    private void OnAddTabButtonClick(TabView sender, object args)
    {
        CreateAndOpenQuickNote(inSplitPane: false);
    }

    private void OnSplitAddTabButtonClick(TabView sender, object args)
    {
        RefreshSplitChooserList();
        SplitTabView.SelectedItem = SplitChooserTabItem;
    }

    private void CreateAndOpenQuickNote(bool inSplitPane = false)
    {
        var nb = new NotebookModel
        {
            Title = $"QuickNote {DateTime.Now:MMM d, HH:mm}",
            PaperTemplate = _settings.DefaultPaperTemplate,
            PaperColor = _settings.DefaultPaperColor,
            PageSize = _settings.DefaultPageSize,
            CanvasMode = _settings.DefaultCanvasMode
        };
        var doc = _store.CreateNotebook(nb, initialPageCount: 1);
        LibraryViewControl.Refresh();
        if (inSplitPane)
        {
            OpenDocumentInSplitView(doc.Id);
        }
        else
        {
            OpenNotebookInTab(doc.Id);
        }
    }

    private async void OpenSettingsDialogAsync()
    {
        if (Content?.XamlRoot == null) return;
        var dlg = new SettingsDialog(_settings);
        ThemeHelper.StyleDialog(dlg, RootSplitGrid);
        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            if (dlg.ResultSettings.ThemeMode != _settings.ThemeMode)
            {
                _themeOverride = null;
            }
            _settings = dlg.ResultSettings;
            if (!IsAutomatedDiagnosticsLaunch)
            {
                _settings.Save();
            }
            ApplyCurrentTheme();
            LibraryViewControl.UpdateSettings(_settings);
            foreach (var tab in _openTabs.Values)
            {
                if (tab.Content is WorkspaceView ws) ws.ApplySettings(_settings);
            }
            foreach (var tab in _splitTabs.Values)
            {
                if (tab.Content is WorkspaceView ws) ws.ApplySettings(_settings);
            }
            PushCanvasBackdropToAllWorkspaces();
        }
    }

    private void OnWorkspaceSettingsMutated(AppSettings updated)
    {
        _settings = updated;
        if (!IsAutomatedDiagnosticsLaunch)
        {
            _settings.Save();
        }
        ApplyCurrentTheme();
        LibraryViewControl.UpdateSettings(_settings);
        foreach (var tab in _openTabs.Values)
        {
            if (tab.Content is WorkspaceView ws) ws.ApplySettings(_settings);
        }
        foreach (var tab in _splitTabs.Values)
        {
            if (tab.Content is WorkspaceView ws) ws.ApplySettings(_settings);
        }
        PushCanvasBackdropToAllWorkspaces();
    }

    private void OpenNotebookInTab(Guid documentId)
    {
        _ = OpenNotebookInTabAndReturn(documentId, showHudByDefault: _settings.ShowTelemetryHudByDefault);
    }

    private void OpenNotebookInTabAtPage(Guid documentId, int pageIndex)
    {
        var ws = OpenNotebookInTabAndReturn(documentId, showHudByDefault: _settings.ShowTelemetryHudByDefault, initialPageIndex: pageIndex);
        ws.NavigateToPage(pageIndex);
    }

    private WorkspaceView OpenNotebookInTabAndReturn(Guid documentId, bool showHudByDefault, int initialPageIndex = 0)
    {
        if (_openTabs.TryGetValue(documentId, out var existingTab))
        {
            MainTabView.SelectedItem = existingTab;
            return (WorkspaceView)existingTab.Content;
        }

        var doc = _store.LoadDocument(documentId) ?? DocumentModel.CreateDefault();
        var workspace = new WorkspaceView(_store, doc, showHudByDefault, _settings, initialPageIndex);
        workspace.SettingsRequested += OpenSettingsDialogAsync;
        workspace.SplitViewRequested += ToggleSplitView;
        workspace.FullScreenRequested += ToggleFullScreen;
        workspace.SettingsChanged += OnWorkspaceSettingsMutated;
        if (_isFullScreen) workspace.SetFullScreenState(true);

        var tab = new TabViewItem
        {
            Header = doc.Title,
            IsClosable = true,
            IconSource = new SymbolIconSource { Symbol = doc.PdfPath != null ? Symbol.Document : Symbol.Edit },
            Content = workspace,
            Tag = documentId
        };

        // Middle-mouse-click to close tab
        tab.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(tab).Properties.IsMiddleButtonPressed)
            {
                CloseTabInternal(tab);
                e.Handled = true;
            }
        };

        // Right-click context menu on Document Tabs
        var tabMenu = new MenuFlyout { MenuFlyoutPresenterStyle = ThemeHelper.GetStyle("UnifiedMenuFlyoutPresenterStyle") };
        var splitItem = new MenuFlyoutItem { Text = "Open in Split View" };
        splitItem.Click += (_, _) => OpenDocumentInSplitView(documentId);
        tabMenu.Items.Add(splitItem);

        tabMenu.Items.Add(new MenuFlyoutSeparator());

        var closeTabItem = new MenuFlyoutItem { Text = "Close Tab" };
        closeTabItem.Click += (_, _) => CloseTabInternal(tab);
        tabMenu.Items.Add(closeTabItem);

        var closeOthersItem = new MenuFlyoutItem { Text = "Close Other Tabs" };
        closeOthersItem.Click += (_, _) => CloseOtherTabs(tab);
        tabMenu.Items.Add(closeOthersItem);

        var closeRightItem = new MenuFlyoutItem { Text = "Close Tabs to Right" };
        closeRightItem.Click += (_, _) => CloseTabsToRight(tab);
        tabMenu.Items.Add(closeRightItem);

        tabMenu.Items.Add(new MenuFlyoutSeparator());

        var renameItem = new MenuFlyoutItem { Text = "Rename Notebook..." };
        renameItem.Click += async (_, _) => await PromptRenameTabNotebookAsync(tab, documentId, workspace);
        tabMenu.Items.Add(renameItem);

        var exportItem = new MenuFlyoutItem { Text = "Export PDF" };
        exportItem.Click += (_, _) => workspace.TriggerExportPdf();
        tabMenu.Items.Add(exportItem);

        tab.ContextFlyout = tabMenu;

        _openTabs[documentId] = tab;
        MainTabView.TabItems.Add(tab);
        MainTabView.SelectedItem = tab;
        SyncWorkspaceTabActiveStates();
        return workspace;
    }

    private void CloseOtherTabs(TabViewItem keepTab)
    {
        var toClose = MainTabView.TabItems
            .OfType<TabViewItem>()
            .Where(t => t != LibraryTabItem && t != keepTab)
            .ToList();
        foreach (var t in toClose) CloseTabInternal(t);
    }

    private void CloseTabsToRight(TabViewItem pivotTab)
    {
        int idx = MainTabView.TabItems.IndexOf(pivotTab);
        if (idx < 0) return;
        var toClose = MainTabView.TabItems
            .OfType<TabViewItem>()
            .Skip(idx + 1)
            .Where(t => t != LibraryTabItem)
            .ToList();
        foreach (var t in toClose) CloseTabInternal(t);
    }

    private async Task PromptRenameTabNotebookAsync(TabViewItem tab, Guid docId, WorkspaceView workspace)
    {
        if (Content?.XamlRoot == null) return;
        var box = new TextBox { Header = "New Notebook Name", Text = workspace.DocumentTitle };
        box.Loaded += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
        var dlg = new ContentDialog
        {
            Title = "Rename Notebook",
            Content = box,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary
        };
        ThemeHelper.StyleDialog(dlg, RootSplitGrid);
        if (await dlg.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(box.Text))
        {
            string trimmed = box.Text.Trim();
            _store.RenameNotebook(docId, trimmed);
            tab.Header = trimmed;
            workspace.UpdateTitle(trimmed);
            if (_splitTabs.TryGetValue(docId, out var splitTab))
            {
                splitTab.Header = trimmed;
                if (splitTab.Content is WorkspaceView sws) sws.UpdateTitle(trimmed);
            }
            LibraryViewControl.Refresh();
            if (IsSplitViewVisible) RefreshSplitChooserList();
        }
    }

    private void CloseTabIfOpen(Guid documentId)
    {
        if (_openTabs.TryGetValue(documentId, out var tab))
        {
            CloseTabInternal(tab);
        }
        if (_splitTabs.TryGetValue(documentId, out var splitTab))
        {
            CloseSplitTabInternal(splitTab);
        }
    }

    // -------------------------------------------------------------------------
    // Symmetric Dual-Pane Split View (Full TabView + Embedded Document Chooser)
    // -------------------------------------------------------------------------

    private bool IsSplitViewVisible => _splitViewReady && SplitViewPane?.Visibility == Visibility.Visible;

    private void EnsureSplitViewReady()
    {
        if (_splitViewReady) return;
        SplitTabView.BringIntoViewRequested += (_, e) => e.Handled = true;
        Motion.AnimateVisibility(SplitViewPane, new Vector2(32, 0));
        Motion.AnimateVisibility(SplitViewSplitter);
        _splitViewReady = true;
    }

    private static void StyleTabStrip(TabView tabView)
    {
        if (FindDescendantByName(tabView, "AddButton") is Button add)
            add.Style = ThemeHelper.GetStyle("AppTabAddButtonStyle");

        // The stock add animation keeps a new tab blank for about half a second. Only slide neighbors.
        if (FindDescendantByName(tabView, "TabListView") is ItemsControl tabs)
            tabs.ItemContainerTransitions = [new RepositionThemeTransition()];
    }

    private void ToggleSplitView()
    {
        if (IsSplitViewVisible)
        {
            CloseSplitView();
        }
        else
        {
            ShowSplitViewPane();
            RefreshSplitChooserList();
            SplitTabView.SelectedItem = SplitChooserTabItem;
        }
    }

    private void ShowSplitViewPane()
    {
        EnsureSplitViewReady();
        if (SplitViewPane.Visibility == Visibility.Visible) return;
        PrimaryPaneColumn.Width = new GridLength(1, GridUnitType.Star);
        SplitPaneColumn.MinWidth = 340;
        SplitPaneColumn.Width = new GridLength(1, GridUnitType.Star);
        SplitViewSplitter.Visibility = Visibility.Visible;
        SplitViewPane.Visibility = Visibility.Visible;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => StyleTabStrip(SplitTabView)); // its template exists only after layout
        UpdateSplitterVisuals();
        UpdateTitleBarInsets();
        SetTabStripVisibility(SplitTabView, !_isFullScreen);
        SyncWorkspaceTabActiveStates();
    }

    private void OpenDocumentInSplitView(Guid documentId)
    {
        ShowSplitViewPane();

        if (_splitTabs.TryGetValue(documentId, out var existing))
        {
            SplitTabView.SelectedItem = existing;
            return;
        }

        var doc = _store.LoadDocument(documentId) ?? DocumentModel.CreateDefault();
        var secondary = new WorkspaceView(_store, doc, _settings.ShowTelemetryHudByDefault, _settings);
        secondary.SettingsRequested += OpenSettingsDialogAsync;
        secondary.SplitViewRequested += CloseSplitView;
        secondary.FullScreenRequested += ToggleFullScreen;
        secondary.SettingsChanged += OnWorkspaceSettingsMutated;
        if (_isFullScreen) secondary.SetFullScreenState(true);

        var tab = new TabViewItem
        {
            Header = doc.Title,
            IsClosable = true,
            IconSource = new SymbolIconSource { Symbol = doc.PdfPath != null ? Symbol.Document : Symbol.Edit },
            Content = secondary,
            Tag = documentId
        };

        // Middle-mouse-click to close split tab
        tab.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(tab).Properties.IsMiddleButtonPressed)
            {
                CloseSplitTabInternal(tab);
                e.Handled = true;
            }
        };

        var tabMenu = new MenuFlyout { MenuFlyoutPresenterStyle = ThemeHelper.GetStyle("UnifiedMenuFlyoutPresenterStyle") };
        var closeItem = new MenuFlyoutItem { Text = "Close Tab" };
        closeItem.Click += (_, _) => CloseSplitTabInternal(tab);
        tabMenu.Items.Add(closeItem);

        var openLeftItem = new MenuFlyoutItem { Text = "Open in Left Pane" };
        openLeftItem.Click += (_, _) => OpenNotebookInTab(documentId);
        tabMenu.Items.Add(openLeftItem);

        tab.ContextFlyout = tabMenu;

        _splitTabs[documentId] = tab;
        SplitTabView.TabItems.Add(tab);
        SplitTabView.SelectedItem = tab;
        SyncWorkspaceTabActiveStates();
    }

    private void RefreshSplitChooserList()
    {
        if (!_splitViewReady) return;
        SplitChooserListHost.Children.Clear();
        string query = SplitChooserSearchBox.Text?.Trim() ?? string.Empty;
        var notebooks = _store.ListNotebooks(allActive: true);

        int shown = 0;
        foreach (var nb in notebooks)
        {
            if (!string.IsNullOrEmpty(query) && !nb.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
                continue;

            var capturedId = nb.Id;
            var coverColor = Color.FromArgb(
                255,
                (byte)((nb.CoverColorArgb >> 16) & 0xFF),
                (byte)((nb.CoverColorArgb >> 8) & 0xFF),
                (byte)(nb.CoverColorArgb & 0xFF));

            var card = new Border
            {
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12),
                Background = ThemeHelper.GetBrush(RootSplitGrid, "AppSurfaceElevatedBrush"),
                BorderBrush = ThemeHelper.GetBrush(RootSplitGrid, "AppBorderHairlineBrush"),
                BorderThickness = new Thickness(1)
            };

            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var swatch = new Border
            {
                Width = 10,
                Height = 32,
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(coverColor),
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(swatch, 0);
            row.Children.Add(swatch);

            var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock
            {
                Text = nb.Title,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = ThemeHelper.GetBrush(RootSplitGrid, "AppTextPrimaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            info.Children.Add(new TextBlock
            {
                Text = nb.PdfPath != null ? "PDF Document" : $"{nb.PageSize} · {nb.PaperTemplate}",
                FontSize = 12,
                Foreground = ThemeHelper.GetBrush(RootSplitGrid, "AppTextMutedBrush")
            });
            Grid.SetColumn(info, 1);
            row.Children.Add(info);

            var openIcon = new FontIcon
            {
                Glyph = "\uE8A7",
                FontSize = 13,
                Foreground = ThemeHelper.GetBrush(RootSplitGrid, "AppTextMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(openIcon, 2);
            row.Children.Add(openIcon);

            card.Child = row;
            Motion.AddCardHover(card);
            card.Tapped += (_, _) => OpenDocumentInSplitView(capturedId);
            SplitChooserListHost.Children.Add(card);
            shown++;
        }

        if (shown == 0)
        {
            SplitChooserListHost.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(query)
                    ? "No notebooks yet. Click QuickNote above to start one."
                    : "No matching notebooks found.",
                FontSize = 13,
                Foreground = ThemeHelper.GetBrush(RootSplitGrid, "AppTextMutedBrush"),
                Margin = new Thickness(4, 12, 4, 0)
            });
        }
    }

    private void OnSplitChooserSearchChanged(object sender, TextChangedEventArgs e) =>
        RefreshSplitChooserList();

    private void OnSplitChooserQuickNoteClick(object sender, RoutedEventArgs e) =>
        CreateAndOpenQuickNote(inSplitPane: true);

    private void OnSplitTabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args) =>
        CloseSplitTabInternal(args.Tab);

    private void OnSplitTabSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_splitViewReady) return;
        SyncWorkspaceTabActiveStates();
        if (ReferenceEquals(SplitTabView.SelectedItem, SplitChooserTabItem))
        {
            RefreshSplitChooserList();
        }
    }

    private void CloseSplitTabInternal(TabViewItem tab)
    {
        if (tab == SplitChooserTabItem) return;
        if (tab.Tag is Guid docId)
        {
            _splitTabs.Remove(docId);
        }
        if (tab.Content is WorkspaceView ws)
        {
            ws.Dispose();
        }
        SplitTabView.TabItems.Remove(tab);
        SyncWorkspaceTabActiveStates();
    }

    private void CloseSplitView()
    {
        if (!_splitViewReady) return;
        foreach (var tab in _splitTabs.Values.ToList())
        {
            CloseSplitTabInternal(tab);
        }
        SplitViewSplitter.Visibility = Visibility.Collapsed;
        SplitViewPane.Visibility = Visibility.Collapsed;
        SplitPaneColumn.MinWidth = 0;
        SplitPaneColumn.Width = new GridLength(0);
        PrimaryPaneColumn.Width = new GridLength(1, GridUnitType.Star);
        _isHoveringSplitter = false;
        _isDraggingSplitter = false;
        UpdateTitleBarInsets();
        SyncWorkspaceTabActiveStates();
    }

    private void UpdateTitleBarInsets()
    {
        try
        {
            if (!AppWindowTitleBar.IsCustomizationSupported() || AppWindow == null) return;
            double scale = RootSplitGrid.XamlRoot?.RasterizationScale ?? 1.0;
            if (scale <= 0.1) scale = 1.0;
            double leftInset = AppWindow.TitleBar.LeftInset / scale;
            double rightInset = AppWindow.TitleBar.RightInset / scale;
            bool splitOpen = IsSplitViewVisible;

            if (_lastTitleBarSplitOpen == splitOpen &&
                Math.Abs(_lastTitleBarLeftInset - leftInset) < 0.5 &&
                Math.Abs(_lastTitleBarRightInset - rightInset) < 0.5)
            {
                return;
            }

            _lastTitleBarLeftInset = leftInset;
            _lastTitleBarRightInset = rightInset;
            _lastTitleBarSplitOpen = splitOpen;

            if (splitOpen)
            {
                AppTitleBarDragRegion.Margin = new Thickness(leftInset, 0, 0, 0);
                if (SplitTitleBarFooter != null)
                {
                    SplitTitleBarFooter.Margin = new Thickness(0, 0, rightInset, 0);
                }
            }
            else
            {
                AppTitleBarDragRegion.Margin = new Thickness(0, 0, rightInset, 0);
                if (SplitTitleBarFooter != null)
                {
                    SplitTitleBarFooter.Margin = new Thickness(0);
                }
            }
        }
        catch { }
    }

    private void ToggleFullScreen() => SetFullScreen(!_isFullScreen);

    private void SetFullScreen(bool enable)
    {
        if (_isFullScreen == enable) return;
        _isFullScreen = enable;

        try
        {
            AppWindow?.SetPresenter(enable ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Overlapped);
        }
        catch { }

        SetTabStripVisibility(MainTabView, !enable);
        if (IsSplitViewVisible)
        {
            SetTabStripVisibility(SplitTabView, !enable);
        }

        foreach (var tab in _openTabs.Values)
        {
            if (tab.Content is WorkspaceView ws) ws.SetFullScreenState(enable);
        }
        foreach (var tab in _splitTabs.Values)
        {
            if (tab.Content is WorkspaceView ws) ws.SetFullScreenState(enable);
        }

        if (!enable)
        {
            UpdateTitleBarInsets();
        }
    }

    private static void SetTabStripVisibility(TabView tabView, bool visible)
    {
        if (FindDescendantByName(tabView, "TabContainerGrid") is FrameworkElement strip)
        {
            var target = visible ? Visibility.Visible : Visibility.Collapsed;
            if (strip.Visibility != target)
            {
                strip.Visibility = target;
            }
        }
    }

    private static DependencyObject? FindDescendantByName(DependencyObject root, string name)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe && fe.Name == name)
                return fe;
            var found = FindDescendantByName(child, name);
            if (found != null)
                return found;
        }
        return null;
    }

    private void OnCloseSplitViewClick(object sender, RoutedEventArgs e) => CloseSplitView();

    private void UpdateSplitterVisuals()
    {
        if (SplitViewSplitter == null || SplitViewSplitterGrip == null) return;
        bool active = _isHoveringSplitter || _isDraggingSplitter;
        SplitViewSplitter.Background = ThemeHelper.GetBrush(RootSplitGrid, active ? "AppAccentSoftBgBrush" : "AppChromeBgBrush");
        SplitViewSplitterGrip.Scale = active ? new Vector3(1f, 1.5f, 1f) : Vector3.One;
        SplitViewSplitterGrip.Background = ThemeHelper.GetBrush(RootSplitGrid, active ? "AppAccentBrush" : "AppTextMutedBrush");
    }

    private void OnSplitterPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isHoveringSplitter = true;
        UpdateSplitterVisuals();
    }

    private void OnSplitterPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isHoveringSplitter = false;
        UpdateSplitterVisuals();
    }

    private void OnSplitterPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _isDraggingSplitter = true;
        SplitViewSplitter.CapturePointer(e.Pointer);
        UpdateSplitterVisuals();
        e.Handled = true;
    }

    private void OnSplitterPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingSplitter) return;
        double totalW = RootSplitGrid.ActualWidth;
        if (totalW <= 720) return;
        var pt = e.GetCurrentPoint(RootSplitGrid).Position;
        double leftW = Math.Clamp(pt.X, 360.0, totalW - 348.0);
        double rightW = Math.Max(340.0, totalW - leftW - 8.0);
        PrimaryPaneColumn.Width = new GridLength(leftW, GridUnitType.Star);
        SplitPaneColumn.Width = new GridLength(rightW, GridUnitType.Star);
        e.Handled = true;
    }

    private void OnSplitterPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingSplitter) return;
        _isDraggingSplitter = false;
        SplitViewSplitter.ReleasePointerCapture(e.Pointer);
        UpdateSplitterVisuals();
        e.Handled = true;
    }

    private void OnSplitterPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _isDraggingSplitter = false;
        UpdateSplitterVisuals();
    }

    private void OnTabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args)
    {
        CloseTabInternal(args.Tab);
    }

    private void CloseTabInternal(TabViewItem tab)
    {
        if (tab == LibraryTabItem) return;
        if (tab.Tag is Guid docId)
        {
            _openTabs.Remove(docId);
        }
        if (tab.Content is WorkspaceView ws)
        {
            ws.Dispose();
        }
        MainTabView.TabItems.Remove(tab);
        SyncWorkspaceTabActiveStates();
        LibraryViewControl.Refresh();
    }

    private void OnTabSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SyncWorkspaceTabActiveStates();
        if (ReferenceEquals(MainTabView.SelectedItem, LibraryTabItem))
        {
            LibraryViewControl.Refresh();
        }
    }

    private void SyncWorkspaceTabActiveStates()
    {
        var activeMainWs = (MainTabView.SelectedItem as TabViewItem)?.Content as WorkspaceView;
        bool splitVisible = IsSplitViewVisible;
        var activeSplitWs = splitVisible
            ? (SplitTabView.SelectedItem as TabViewItem)?.Content as WorkspaceView
            : null;

        foreach (var tab in _openTabs.Values)
        {
            if (tab.Content is WorkspaceView ws)
            {
                ws.SetTabActive(ReferenceEquals(ws, activeMainWs));
                ws.SetSplitViewActive(splitVisible);
            }
        }

        foreach (var tab in _splitTabs.Values)
        {
            if (tab.Content is WorkspaceView ws)
            {
                ws.SetTabActive(ReferenceEquals(ws, activeSplitWs));
                ws.SetSplitViewActive(splitVisible);
            }
        }
    }

    private WorkspaceView? ActiveWorkspace =>
        (MainTabView.SelectedItem as TabViewItem)?.Content as WorkspaceView;

    private void OnLibraryViewFirstLoaded(object sender, RoutedEventArgs e)
    {
        if (!_hasLibraryLoaded)
        {
            _hasLibraryLoaded = true;
            TryCompleteLaunchReady();
        }
    }

    private void TryCompleteLaunchReady()
    {
        if (_hasActivated && _hasLibraryLoaded)
        {
            _launchReadyTcs.TrySetResult(Program.AppLaunchStopwatch.Elapsed.TotalMilliseconds);
        }
    }

    private Task WaitForUiIdleAsync()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => tcs.TrySetResult());
        return tcs.Task;
    }

    private static double Median(IReadOnlyList<double> values)
    {
        if (values.Count == 0) return 0.0;
        var sorted = values.OrderBy(v => v).ToArray();
        int mid = sorted.Length / 2;
        return sorted.Length % 2 == 1
            ? sorted[mid]
            : (sorted[mid - 1] + sorted[mid]) * 0.5;
    }

    private async Task RunSwiftnessBenchAsync()
    {
        int errorCount = 0;
        double appLaunchToActivatedMs = 0;
        double sqliteOpenExistingDbMs = 0;
        double notebookOpenSmallMs = 0;
        double notebookOpen10kMs = 0;
        double tabSwitchToLibraryMs = 0;
        double tabSwitchToNotebookMs = 0;
        double inactiveTabWakeupsPerSec = 0;
        double steadyWorkingSetMb = 0;
        double peakWorkingSetMb = 0;
        double residentVramMb = 0;
        double framePrepP99Ms = 0;

        int seededNotebooks = 0;
        int smallActiveStrokes = 0;
        int heavyActiveStrokes = 0;
        bool heavySwapChainAttached = false;
        long inactiveWakeupCount = 0;
        double inactiveSampleActualMs = 0;
        const int lightCount = 23;
        const int smallStrokeCount = 100;
        const int heavyStrokeCount = 10_000;
        const int tabSwitchRuns = 5;
        const int inactiveSampleMs = 400;

        try
        {
            // 1. Wait for Window.Activated + first LibraryView loaded
            try
            {
                appLaunchToActivatedMs = await _launchReadyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
                appLaunchToActivatedMs = Program.AppLaunchStopwatch.Elapsed.TotalMilliseconds;
                errorCount++;
            }

            // 2. Seed realistic library in ephemeral DB: 25 notebooks (23 light + 1 small 100-stroke + 1 heavy 10k-stroke)
            Guid warmupId = Guid.Empty;
            Guid smallId = Guid.Empty;
            Guid heavy10kId = Guid.Empty;

            await Task.Run(() =>
            {
                for (int i = 0; i < lightCount; i++)
                {
                    var lightDoc = _store.CreateNotebook(new NotebookModel
                    {
                        Title = $"Lecture Notes {i + 1:D2}",
                        PaperTemplate = PaperTemplate.Ruled,
                        PaperColor = PaperColor.White,
                        CanvasMode = CanvasMode.FixedPages
                    }, initialPageCount: 1);
                    if (i == 0) warmupId = lightDoc.Id;
                    seededNotebooks++;
                }

                var smallDoc = _store.CreateNotebook(new NotebookModel
                {
                    Title = "Small Notebook 100",
                    PaperTemplate = PaperTemplate.Ruled,
                    PaperColor = PaperColor.White,
                    CanvasMode = CanvasMode.FixedPages
                }, initialPageCount: 1);
                smallId = smallDoc.Id;
                var smallPageId = smallDoc.Pages[0].PageId;
                var smallStrokes = StressFixtures.GenerateRealistic10kStrokes(smallStrokeCount, pageIndex: 0, seed: 101);
                _store.ExecuteInTransaction(() =>
                {
                    foreach (var s in smallStrokes) _store.UpsertStroke(smallId, s, smallPageId);
                });
                seededNotebooks++;

                var heavyDoc = _store.CreateNotebook(new NotebookModel
                {
                    Title = "Heavy Notebook 10k",
                    PaperTemplate = PaperTemplate.Ruled,
                    PaperColor = PaperColor.White,
                    CanvasMode = CanvasMode.FixedPages
                }, initialPageCount: 1);
                heavy10kId = heavyDoc.Id;
                var heavyPageId = heavyDoc.Pages[0].PageId;
                var heavyStrokes = StressFixtures.GenerateRealistic10kStrokes(heavyStrokeCount, pageIndex: 0, seed: 42);
                _store.ExecuteInTransaction(() =>
                {
                    foreach (var s in heavyStrokes) _store.UpsertStroke(heavy10kId, s, heavyPageId);
                });
                seededNotebooks++;
            });

            // 3. Reopen SqliteStore fresh against the populated DB to simulate real launch
            _store.Dispose();
            var swSqlite = Stopwatch.StartNew();
            _store = new SqliteStore(_ephemeralDbPath!, synchronousFull: true);
            swSqlite.Stop();
            sqliteOpenExistingDbMs = swSqlite.Elapsed.TotalMilliseconds;

            LibraryViewControl.Initialize(_store, this, _settings);
            await WaitForUiIdleAsync();

            double ticksToMs = 1000.0 / Stopwatch.Frequency;

            // Warm up WorkspaceView XAML/graphics/JIT once so small vs 10k open timings are measured on equal warm footing
            using (var ctsWarmup = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            {
                var warmupWs = OpenNotebookInTabAndReturn(warmupId, showHudByDefault: false);
                await warmupWs.WaitForFirstPresentedFrameTimestampAsync(0, ctsWarmup.Token);
            }
            if (_openTabs.TryGetValue(warmupId, out var warmupTab))
            {
                CloseTabInternal(warmupTab);
                await WaitForUiIdleAsync();
            }

            // 4. Open small 100-stroke notebook -> first presented SwapChain frame
            using (var ctsSmall = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            {
                long t0 = Stopwatch.GetTimestamp();
                var smallWs = OpenNotebookInTabAndReturn(smallId, showHudByDefault: false);
                long tFrame = await smallWs.WaitForFirstPresentedFrameTimestampAsync(smallStrokeCount, ctsSmall.Token);
                notebookOpenSmallMs = (tFrame - t0) * ticksToMs;
                smallActiveStrokes = smallWs.LatestTelemetry.ActiveStrokeCount;
            }

            // Close small tab so the 10k measurement runs as a clean single-tab open + memory snapshot
            if (_openTabs.TryGetValue(smallId, out var smallTab))
            {
                CloseTabInternal(smallTab);
                await WaitForUiIdleAsync();
            }

            // 5. Open heavy 10k-stroke notebook -> first presented SwapChain frame
            WorkspaceView heavyWs;
            using (var ctsHeavy = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            {
                long t0 = Stopwatch.GetTimestamp();
                heavyWs = OpenNotebookInTabAndReturn(heavy10kId, showHudByDefault: false);
                long tFrame = await heavyWs.WaitForFirstPresentedFrameTimestampAsync(heavyStrokeCount, ctsHeavy.Token);
                notebookOpen10kMs = (tFrame - t0) * ticksToMs;
                heavyActiveStrokes = heavyWs.LatestTelemetry.ActiveStrokeCount;
                heavySwapChainAttached = heavyWs.LatestTelemetry.SwapChainAttached;
            }

            if (!heavySwapChainAttached || heavyActiveStrokes < heavyStrokeCount)
            {
                errorCount++;
            }

            var heavyTab = _openTabs[heavy10kId];
            await WaitForUiIdleAsync();

            // 6. Measure tab switching: 5x (10k tab -> Library tab) and 5x (Library tab -> 10k tab)
            var toLibrarySamples = new List<double>(tabSwitchRuns);
            var toNotebookSamples = new List<double>(tabSwitchRuns);
            var swTab = new Stopwatch();

            for (int i = 0; i < tabSwitchRuns; i++)
            {
                swTab.Restart();
                MainTabView.SelectedItem = LibraryTabItem;
                await WaitForUiIdleAsync();
                swTab.Stop();
                toLibrarySamples.Add(swTab.Elapsed.TotalMilliseconds);

                swTab.Restart();
                MainTabView.SelectedItem = heavyTab;
                await WaitForUiIdleAsync();
                swTab.Stop();
                toNotebookSamples.Add(swTab.Elapsed.TotalMilliseconds);
            }

            tabSwitchToLibraryMs = Median(toLibrarySamples);
            tabSwitchToNotebookMs = Median(toNotebookSamples);

            // 7. Measure inactive tab render-loop wakeups while switched to Library tab for 400 ms
            MainTabView.SelectedItem = LibraryTabItem;
            await WaitForUiIdleAsync();
            await Task.Delay(50);

            long iterStart = heavyWs.RenderLoopIterations;
            long wakeT0 = Stopwatch.GetTimestamp();
            await Task.Delay(inactiveSampleMs);
            long iterEnd = heavyWs.RenderLoopIterations;
            long wakeT1 = Stopwatch.GetTimestamp();

            inactiveWakeupCount = iterEnd - iterStart;
            inactiveSampleActualMs = (wakeT1 - wakeT0) * ticksToMs;
            inactiveTabWakeupsPerSec = inactiveSampleActualMs > 0
                ? inactiveWakeupCount / (inactiveSampleActualMs / 1000.0)
                : 0.0;

            // 8. Switch back to 10k tab, run a brief steady-state frame burst, and snapshot frozen resource metrics
            MainTabView.SelectedItem = heavyTab;
            await WaitForUiIdleAsync();
            await heavyWs.RunSteadyFrameBurstAsync(30);

            var snap = heavyWs.LatestTelemetry;
            residentVramMb = snap.ResidentVramMb;
            framePrepP99Ms = snap.FrameP99Ms;

            using var proc = Process.GetCurrentProcess();
            proc.Refresh();
            steadyWorkingSetMb = proc.WorkingSet64 / (1024.0 * 1024.0);
            peakWorkingSetMb = proc.PeakWorkingSet64 / (1024.0 * 1024.0);
        }
        catch
        {
            errorCount++;
        }

        var report = new
        {
            appLaunchToActivatedMs = Math.Round(appLaunchToActivatedMs, 2),
            sqliteOpenExistingDbMs = Math.Round(sqliteOpenExistingDbMs, 2),
            notebookOpenSmallMs = Math.Round(notebookOpenSmallMs, 2),
            notebookOpen10kMs = Math.Round(notebookOpen10kMs, 2),
            tabSwitchToLibraryMs = Math.Round(tabSwitchToLibraryMs, 2),
            tabSwitchToNotebookMs = Math.Round(tabSwitchToNotebookMs, 2),
            inactiveTabWakeupsPerSec = Math.Round(inactiveTabWakeupsPerSec, 1),
            steadyWorkingSetMb = Math.Round(steadyWorkingSetMb, 2),
            peakWorkingSetMb = Math.Round(peakWorkingSetMb, 2),
            residentVramMb = Math.Round(residentVramMb, 2),
            framePrepP99Ms = Math.Round(framePrepP99Ms, 2),
            errorCount,
            workDone = new
            {
                seededNotebooks,
                smallStrokeCount,
                smallActiveStrokes,
                heavyStrokeCount,
                heavyActiveStrokes,
                heavySwapChainAttached,
                tabSwitchRuns,
                inactiveWakeupCount,
                inactiveSampleActualMs = Math.Round(inactiveSampleActualMs, 1)
            }
        };

        if (!string.IsNullOrWhiteSpace(_options.DiagnosticsOutPath))
        {
            var dir = Path.GetDirectoryName(_options.DiagnosticsOutPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(_options.DiagnosticsOutPath, json);
        }
    }

    private async Task RunInkPerfBenchAsync()
    {
        int errorCount = 0;
        const int seededStrokes = 10_000;
        WorkspaceView.InkPerfBenchResult? bench = null;
        double steadyWorkingSetMb = 0;
        double peakWorkingSetMb = 0;
        double residentVramMb = 0;
        int residentTileCount = 0;
        bool swapChainAttached = false;

        try
        {
            try
            {
                await _launchReadyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
                errorCount++;
            }

            Guid docId = Guid.Empty;
            await Task.Run(() =>
            {
                var doc = _store.CreateNotebook(new NotebookModel
                {
                    Title = "Ink Perf 10k",
                    PaperTemplate = PaperTemplate.Ruled,
                    PaperColor = PaperColor.White,
                    CanvasMode = CanvasMode.FixedPages
                }, initialPageCount: 10);
                docId = doc.Id;
                var page0Id = doc.Pages[0].PageId;
                var strokes = StressFixtures.GenerateRealistic10kStrokes(seededStrokes, pageIndex: 0, seed: 42);
                _store.ExecuteInTransaction(() =>
                {
                    foreach (var s in strokes) _store.UpsertStroke(docId, s, page0Id);
                });
            });

            var workspace = OpenNotebookInTabAndReturn(docId, showHudByDefault: false);
            using (var ctsInit = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            {
                await workspace.WaitForFirstPresentedFrameTimestampAsync(seededStrokes, ctsInit.Token);
            }
            await WaitForUiIdleAsync();
            await Task.Delay(80);

            using (var ctsBench = new CancellationTokenSource(TimeSpan.FromSeconds(45)))
            {
                bench = await workspace.RunInkPerfBenchAsync(ctsBench.Token);
            }

            errorCount += bench.ErrorCount;
            var snap = workspace.LatestTelemetry;
            swapChainAttached = snap.SwapChainAttached;
            residentVramMb = snap.ResidentVramMb;
            residentTileCount = snap.ResidentTileCount;
            if (!swapChainAttached) errorCount++;

            using var proc = Process.GetCurrentProcess();
            proc.Refresh();
            steadyWorkingSetMb = proc.WorkingSet64 / (1024.0 * 1024.0);
            peakWorkingSetMb = proc.PeakWorkingSet64 / (1024.0 * 1024.0);
        }
        catch
        {
            errorCount++;
        }

        var report = new
        {
            inputToPresentP50Ms = Math.Round(bench?.InputToPresentP50Ms ?? 0.0, 2),
            inputToPresentP95Ms = Math.Round(bench?.InputToPresentP95Ms ?? 0.0, 2),
            inputToPresentP99Ms = Math.Round(bench?.InputToPresentP99Ms ?? 0.0, 2),
            wetFramePrepShortStrokeP99Ms = Math.Round(bench?.WetFramePrepShortStrokeP99Ms ?? 0.0, 2),
            wetFramePrepLongStrokeP99Ms = Math.Round(bench?.WetFramePrepLongStrokeP99Ms ?? 0.0, 2),
            drawEndCommitP95Ms = Math.Round(bench?.DrawEndCommitP95Ms ?? 0.0, 2),
            drawEndCommitP99Ms = Math.Round(bench?.DrawEndCommitP99Ms ?? 0.0, 2),
            panZoomFrameP95Ms = Math.Round(bench?.PanZoomFrameP95Ms ?? 0.0, 2),
            panZoomFrameP99Ms = Math.Round(bench?.PanZoomFrameP99Ms ?? 0.0, 2),
            panZoomMaxFrameMs = Math.Round(bench?.PanZoomMaxFrameMs ?? 0.0, 2),
            droppedFrames120HzPct = Math.Round(bench?.DroppedFrames120HzPct ?? 0.0, 2),
            droppedFrames60HzPct = Math.Round(bench?.DroppedFrames60HzPct ?? 0.0, 2),
            eraseFrameP95Ms = Math.Round(bench?.EraseFrameP95Ms ?? 0.0, 2),
            eraseFrameP99Ms = Math.Round(bench?.EraseFrameP99Ms ?? 0.0, 2),
            steadyWorkingSetMb = Math.Round(steadyWorkingSetMb, 2),
            peakWorkingSetMb = Math.Round(peakWorkingSetMb, 2),
            residentVramMb = Math.Round(residentVramMb, 2),
            errorCount,
            workDone = new
            {
                seededStrokes,
                swapChainAttached,
                residentTileCount,
                phase1Strokes = bench?.Phase1Strokes ?? 0,
                phase1Samples = bench?.Phase1Samples ?? 0,
                phase2Strokes = bench?.Phase2Strokes ?? 0,
                phase2ShortFrames = bench?.Phase2ShortFrames ?? 0,
                phase2LongFrames = bench?.Phase2LongFrames ?? 0,
                phase3Strokes = bench?.Phase3Strokes ?? 0,
                phase3DrawEndSamples = bench?.Phase3DrawEndSamples ?? 0,
                phase4PanSteps = bench?.Phase4PanSteps ?? 0,
                phase4ZoomSteps = bench?.Phase4ZoomSteps ?? 0,
                phase5StrokeEraseSamples = bench?.Phase5StrokeEraseSamples ?? 0,
                phase5PrecisionEraseSamples = bench?.Phase5PrecisionEraseSamples ?? 0,
                strokesBeforeErase = bench?.StrokesBeforeErase ?? 0,
                strokesAfterErase = bench?.StrokesAfterErase ?? 0
            }
        };

        if (!string.IsNullOrWhiteSpace(_options.DiagnosticsOutPath))
        {
            var dir = Path.GetDirectoryName(_options.DiagnosticsOutPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(_options.DiagnosticsOutPath, json);
        }
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (!_hasActivated)
        {
            _hasActivated = true;
            TryCompleteLaunchReady();
        }

        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            ActiveWorkspace?.OnWindowFocusLost();
            if (_splitViewReady && (SplitTabView?.SelectedItem as TabViewItem)?.Content is WorkspaceView sws)
            {
                sws.OnWindowFocusLost();
            }
        }
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrlState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        var shiftState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
        bool ctrl = (ctrlState & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
        bool shift = (shiftState & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;

        if (e.Key == VirtualKey.F11)
        {
            ToggleFullScreen();
            e.Handled = true;
            return;
        }
        if (e.Key == VirtualKey.Escape && _isFullScreen && ActiveWorkspace?.IsEditingTextBox != true)
        {
            SetFullScreen(false);
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == VirtualKey.W && MainTabView.SelectedItem is TabViewItem activeTab && activeTab != LibraryTabItem)
        {
            CloseTabInternal(activeTab);
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == VirtualKey.N)
        {
            CreateAndOpenQuickNote(inSplitPane: false);
            e.Handled = true;
            return;
        }

        ActiveWorkspace?.HandleKeyDown(e.Key, ctrl, shift);
    }

    private void OnKeyUp(object sender, KeyRoutedEventArgs e)
    {
        ActiveWorkspace?.HandleKeyUp(e.Key);
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        CloseSplitView();
        foreach (var tab in _openTabs.Values.ToList())
        {
            if (tab.Content is WorkspaceView ws)
            {
                ws.Dispose();
            }
        }
        _openTabs.Clear();
        _store.Dispose();

        if (!string.IsNullOrEmpty(_ephemeralDbPath))
        {
            TryDelete(_ephemeralDbPath);
            TryDelete(_ephemeralDbPath + "-wal");
            TryDelete(_ephemeralDbPath + "-shm");
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
