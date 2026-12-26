using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using UNotes.App.Views;
using UNotes.Core.Model;
using UNotes.Core.Storage;
using Windows.System;

namespace UNotes.App;

public sealed partial class MainWindow : Window
{
    private readonly AppLaunchOptions _options;
    private readonly SqliteStore _store;
    private readonly string? _ephemeralDbPath;
    private readonly Dictionary<Guid, TabViewItem> _openTabs = new();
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

        LibraryViewControl.Initialize(_store, this);
        LibraryViewControl.OpenNotebookRequested += OpenNotebookInTab;
        LibraryViewControl.NotebookTrashed += CloseTabIfOpen;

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
        var doc = _store.CreateQuickNote();
        LibraryViewControl.Refresh();
        OpenNotebookInTab(doc.Id);
    }

    private void OpenNotebookInTab(Guid documentId)
    {
        _ = OpenNotebookInTabAndReturn(documentId, showHudByDefault: false);
    }

    private WorkspaceView OpenNotebookInTabAndReturn(Guid documentId, bool showHudByDefault)
    {
        if (_openTabs.TryGetValue(documentId, out var existingTab))
        {
            MainTabView.SelectedItem = existingTab;
            return (WorkspaceView)existingTab.Content;
        }

        var doc = _store.LoadDocument(documentId) ?? DocumentModel.CreateDefault();
        var workspace = new WorkspaceView(_store, doc, showHudByDefault);

        var tab = new TabViewItem
        {
            Header = doc.Title,
            IsClosable = true,
            IconSource = new SymbolIconSource { Symbol = doc.PdfPath != null ? Symbol.Document : Symbol.Edit },
            Content = workspace,
            Tag = documentId
        };

        _openTabs[documentId] = tab;
        MainTabView.TabItems.Add(tab);
        MainTabView.SelectedItem = tab;
        return workspace;
    }

    private void CloseTabIfOpen(Guid documentId)
    {
        if (_openTabs.TryGetValue(documentId, out var tab))
        {
            CloseTabInternal(tab);
        }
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
        ActiveWorkspace?.HandleKeyDown(e.Key, ctrl, shift);
    }

    private void OnKeyUp(object sender, KeyRoutedEventArgs e)
    {
        ActiveWorkspace?.HandleKeyUp(e.Key);
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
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
