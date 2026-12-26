using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using UNotes.App.Views;
using UNotes.Core.Model;
using UNotes.Core.Settings;
using UNotes.Core.Storage;
using Windows.System;

namespace UNotes.App;

public sealed partial class MainWindow : Window
{
    private readonly AppLaunchOptions _options;
    private readonly SqliteStore _store;
    private readonly string? _ephemeralDbPath;
    private readonly Dictionary<Guid, TabViewItem> _openTabs = new();
    private WorkspaceView? _splitWorkspace;
    private Guid? _splitDocumentId;
    private bool _isDraggingSplitter;
    private AppSettings _settings;
    private bool _diagnosticsStarted;

    private bool IsAutomatedDiagnosticsLaunch =>
        _options.Benchmark ||
        _options.Stress10k ||
        _options.SimulateDeviceLost ||
        !string.IsNullOrWhiteSpace(_options.DiagnosticsOutPath) ||
        _options.ExitAfterDiagnostics;

    public MainWindow(AppLaunchOptions options)
    {
        _options = options;
        InitializeComponent();

        if (IsAutomatedDiagnosticsLaunch)
        {
            _ephemeralDbPath = Path.Combine(Path.GetTempPath(), $"unotes-diag-{Guid.NewGuid():N}.db");
            _store = new SqliteStore(_ephemeralDbPath, synchronousFull: false);
        }
        else
        {
            string appData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "uNotes",
                "library.db");
            _store = new SqliteStore(appData, synchronousFull: true);
        }

        _settings = IsAutomatedDiagnosticsLaunch ? new AppSettings() : AppSettings.Load();

        LibraryViewControl.Initialize(_store, this, _settings);
        LibraryViewControl.OpenNotebookRequested += OpenNotebookInTab;
        LibraryViewControl.NotebookTrashed += CloseTabIfOpen;
        LibraryViewControl.SettingsRequested += OpenSettingsDialogAsync;

        MainTabView.Loaded += OnMainTabViewLoaded;
        Activated += OnWindowActivated;
        Closed += OnWindowClosed;

        Content.KeyDown += OnKeyDown;
        Content.KeyUp += OnKeyUp;
    }

    private async void OnMainTabViewLoaded(object sender, RoutedEventArgs e)
    {
        if (_diagnosticsStarted) return;

        if (IsAutomatedDiagnosticsLaunch || !string.IsNullOrWhiteSpace(_options.OpenPdfPath))
        {
            _diagnosticsStarted = true;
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
        CreateAndOpenQuickNote();
    }

    private void CreateAndOpenQuickNote()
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
        OpenNotebookInTab(doc.Id);
    }

    private async void OpenSettingsDialogAsync()
    {
        if (Content?.XamlRoot == null) return;
        var dlg = new SettingsDialog(_settings)
        {
            XamlRoot = Content.XamlRoot
        };
        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            _settings = dlg.ResultSettings;
            if (!IsAutomatedDiagnosticsLaunch)
            {
                _settings.Save();
            }
            LibraryViewControl.UpdateSettings(_settings);
            foreach (var tab in _openTabs.Values)
            {
                if (tab.Content is WorkspaceView ws)
                {
                    ws.ApplySettings(_settings);
                }
            }
            _splitWorkspace?.ApplySettings(_settings);
        }
    }

    private void OnWorkspaceSettingsMutated(AppSettings updated)
    {
        _settings = updated;
        if (!IsAutomatedDiagnosticsLaunch)
        {
            _settings.Save();
        }
        LibraryViewControl.UpdateSettings(_settings);
        foreach (var tab in _openTabs.Values)
        {
            if (tab.Content is WorkspaceView ws)
            {
                ws.ApplySettings(_settings);
            }
        }
        _splitWorkspace?.ApplySettings(_settings);
    }

    private void OpenNotebookInTab(Guid documentId)
    {
        _ = OpenNotebookInTabAndReturn(documentId, showHudByDefault: _settings.ShowTelemetryHudByDefault);
    }

    private WorkspaceView OpenNotebookInTabAndReturn(Guid documentId, bool showHudByDefault)
    {
        if (_openTabs.TryGetValue(documentId, out var existingTab))
        {
            MainTabView.SelectedItem = existingTab;
            return (WorkspaceView)existingTab.Content;
        }

        var doc = _store.LoadDocument(documentId) ?? DocumentModel.CreateDefault();
        var workspace = new WorkspaceView(_store, doc, showHudByDefault, _settings);
        workspace.SettingsRequested += OpenSettingsDialogAsync;
        workspace.SplitViewRequested += () => _ = PromptOpenSplitViewAsync(documentId);
        workspace.SettingsChanged += OnWorkspaceSettingsMutated;

        var tab = new TabViewItem
        {
            Header = doc.Title,
            IsClosable = true,
            IconSource = new SymbolIconSource { Symbol = doc.PdfPath != null ? Symbol.Document : Symbol.Edit },
            Content = workspace,
            Tag = documentId
        };

        // Right-click context menu on Document Tabs
        var tabMenu = new MenuFlyout();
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
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot
        };
        if (await dlg.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(box.Text))
        {
            string trimmed = box.Text.Trim();
            _store.RenameNotebook(docId, trimmed);
            tab.Header = trimmed;
            workspace.UpdateTitle(trimmed);
            LibraryViewControl.Refresh();
        }
    }

    private void CloseTabIfOpen(Guid documentId)
    {
        if (_openTabs.TryGetValue(documentId, out var tab))
        {
            CloseTabInternal(tab);
        }
        if (_splitDocumentId == documentId)
        {
            CloseSplitView();
        }
    }

    // -------------------------------------------------------------------------
    // Split View (Side-by-Side Two Documents)
    // -------------------------------------------------------------------------

    private async Task PromptOpenSplitViewAsync(Guid currentDocumentId)
    {
        if (Content?.XamlRoot == null) return;

        var notebooks = _store.ListNotebooks(allActive: true);
        var list = new ListView
        {
            MaxHeight = 320,
            SelectionMode = ListViewSelectionMode.Single
        };

        var items = new List<(Guid? Id, string Label)>();
        foreach (var nb in notebooks)
        {
            string suffix = nb.Id == currentDocumentId ? " (Current)" : string.Empty;
            items.Add((nb.Id, $"{nb.Title}{suffix}"));
        }
        items.Add((null, "+ New QuickNote in Split View"));

        foreach (var item in items)
        {
            list.Items.Add(item.Label);
        }
        if (items.Count > 0)
        {
            int defaultIdx = items.FindIndex(x => x.Id.HasValue && x.Id.Value != currentDocumentId);
            list.SelectedIndex = defaultIdx >= 0 ? defaultIdx : 0;
        }

        var dlg = new ContentDialog
        {
            Title = "Open in Split View",
            Content = list,
            PrimaryButtonText = "Open Right Pane",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary && list.SelectedIndex >= 0 && list.SelectedIndex < items.Count)
        {
            var chosen = items[list.SelectedIndex];
            if (chosen.Id.HasValue)
            {
                OpenDocumentInSplitView(chosen.Id.Value);
            }
            else
            {
                var nb = new NotebookModel
                {
                    Title = $"QuickNote {DateTime.Now:MMM d, HH:mm}",
                    PaperTemplate = _settings.DefaultPaperTemplate,
                    PaperColor = _settings.DefaultPaperColor,
                    PageSize = _settings.DefaultPageSize,
                    CanvasMode = _settings.DefaultCanvasMode
                };
                var created = _store.CreateNotebook(nb, initialPageCount: 1);
                LibraryViewControl.Refresh();
                OpenDocumentInSplitView(created.Id);
            }
        }
    }

    private void OpenDocumentInSplitView(Guid documentId)
    {
        CloseSplitView();

        var doc = _store.LoadDocument(documentId) ?? DocumentModel.CreateDefault();
        var secondary = new WorkspaceView(_store, doc, _settings.ShowTelemetryHudByDefault, _settings);
        secondary.SettingsRequested += OpenSettingsDialogAsync;
        secondary.SplitViewRequested += CloseSplitView;
        secondary.SettingsChanged += OnWorkspaceSettingsMutated;

        _splitWorkspace = secondary;
        _splitDocumentId = documentId;
        TxtSplitViewTitle.Text = doc.Title;
        SplitViewHost.Content = secondary;

        PrimaryPaneColumn.Width = new GridLength(1, GridUnitType.Star);
        SplitPaneColumn.MinWidth = 340;
        SplitPaneColumn.Width = new GridLength(1, GridUnitType.Star);
        SplitViewSplitter.Visibility = Visibility.Visible;
        SplitViewPane.Visibility = Visibility.Visible;
    }

    private void CloseSplitView()
    {
        if (_splitWorkspace != null)
        {
            SplitViewHost.Content = null;
            _splitWorkspace.Dispose();
            _splitWorkspace = null;
        }
        _splitDocumentId = null;
        SplitViewSplitter.Visibility = Visibility.Collapsed;
        SplitViewPane.Visibility = Visibility.Collapsed;
        SplitPaneColumn.MinWidth = 0;
        SplitPaneColumn.Width = new GridLength(0);
        PrimaryPaneColumn.Width = new GridLength(1, GridUnitType.Star);
    }

    private void OnCloseSplitViewClick(object sender, RoutedEventArgs e) => CloseSplitView();

    private void OnSplitterPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _isDraggingSplitter = true;
        SplitViewSplitter.CapturePointer(e.Pointer);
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
        e.Handled = true;
    }

    private void OnSplitterPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        _isDraggingSplitter = false;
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
        LibraryViewControl.Refresh();
    }

    private void OnTabSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(MainTabView.SelectedItem, LibraryTabItem))
        {
            LibraryViewControl.Refresh();
        }
    }

    private WorkspaceView? ActiveWorkspace =>
        (MainTabView.SelectedItem as TabViewItem)?.Content as WorkspaceView;

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            ActiveWorkspace?.OnWindowFocusLost();
        }
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrlState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        var shiftState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
        bool ctrl = (ctrlState & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;
        bool shift = (shiftState & Windows.UI.Core.CoreVirtualKeyStates.Down) == Windows.UI.Core.CoreVirtualKeyStates.Down;

        if (ctrl && e.Key == VirtualKey.W && MainTabView.SelectedItem is TabViewItem activeTab && activeTab != LibraryTabItem)
        {
            CloseTabInternal(activeTab);
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == VirtualKey.N)
        {
            CreateAndOpenQuickNote();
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
