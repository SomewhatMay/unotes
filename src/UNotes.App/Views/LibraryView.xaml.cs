using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using UNotes.Core.Model;
using UNotes.Core.Packaging;
using UNotes.Core.Pdf;
using UNotes.Core.Settings;
using UNotes.Core.Storage;
using Windows.Storage.Pickers;
using Windows.UI;
using WinRT.Interop;

namespace UNotes.App.Views;

public sealed partial class LibraryView : UserControl
{
    private enum LibrarySection { Documents, Favorites, Trash }

    private SqliteStore? _store;
    private Window? _hostWindow;
    private LibrarySection _activeSection = LibrarySection.Documents;
    private Guid? _currentFolderId;
    private string _searchQuery = string.Empty;

    private bool _hasRenderedOnce;
    private SqliteStore? _lastRenderedStore;
    private long _lastRenderedLibraryVersion = -1;
    private LibrarySection _lastRenderedSection;
    private Guid? _lastRenderedFolderId;
    private string _lastRenderedSearchQuery = string.Empty;
    private bool _lastRenderedThemeIsDark;

    private SqliteStore? _cachedPageCountsStore;
    private long _cachedPageCountsVersion = -1;
    private readonly Dictionary<Guid, int> _cachedPageCounts = new();

    private static readonly (string Name, uint Argb)[] CoverSwatches =
    [
        ("Ocean Blue", 0xFF2B629B),
        ("Deep Teal", 0xFF2D6E73),
        ("Cobalt Slate", 0xFF285F99),
        ("Emerald", 0xFF0F766E),
        ("Amber Gold", 0xFFB45309),
        ("Mist Paper", 0xFFEAF1F7)
    ];

    public event Action<Guid>? OpenNotebookRequested;
    public event Action<Guid, int>? OpenNotebookAtPageRequested;
    public event Action<Guid>? NotebookTrashed;
    public event Action? SettingsRequested;

    private AppSettings _settings = new();

    public LibraryView()
    {
        InitializeComponent();
        ActualThemeChanged += (_, _) => Refresh();
    }

    public void Initialize(SqliteStore store, Window hostWindow, AppSettings? settings = null)
    {
        _store = store;
        _hostWindow = hostWindow;
        _settings = settings ?? new AppSettings();
        _hasRenderedOnce = false;
        Refresh(force: true);
    }

    public void UpdateSettings(AppSettings settings)
    {
        _settings = settings;
    }

    public void Refresh(bool force = false)
    {
        if (_store == null) return;

        long currentVersion = _store.LibraryVersion;
        bool isDark = ActualTheme == ElementTheme.Dark;
        string normalizedQuery = _searchQuery ?? string.Empty;

        if (!force &&
            _hasRenderedOnce &&
            ReferenceEquals(_lastRenderedStore, _store) &&
            _lastRenderedLibraryVersion == currentVersion &&
            _lastRenderedSection == _activeSection &&
            _lastRenderedFolderId == _currentFolderId &&
            string.Equals(_lastRenderedSearchQuery, normalizedQuery, StringComparison.Ordinal) &&
            _lastRenderedThemeIsDark == isDark)
        {
            return;
        }

        // Animate only real navigation; edits, searches and theme changes update in place.
        bool navigated = _hasRenderedOnce &&
            (_lastRenderedSection != _activeSection || _lastRenderedFolderId != _currentFolderId);

        _hasRenderedOnce = true;
        _lastRenderedStore = _store;
        _lastRenderedLibraryVersion = currentVersion;
        _lastRenderedSection = _activeSection;
        _lastRenderedFolderId = _currentFolderId;
        _lastRenderedSearchQuery = normalizedQuery;
        _lastRenderedThemeIsDark = isDark;

        UpdateNavHighlight();
        RebuildBreadcrumb();
        BtnEmptyTrash.Visibility = _activeSection == LibrarySection.Trash ? Visibility.Visible : Visibility.Collapsed;

        LibraryGrid.Items.Clear();
        if (navigated)
        {
            Motion.Enter(LibraryGrid);
            Motion.Enter(EmptyStatePanel);
        }

        if (!string.IsNullOrWhiteSpace(_searchQuery))
        {
            SectionTitleText.Visibility = Visibility.Visible;
            SectionTitleText.Text = $"Search: \"{_searchQuery.Trim()}\"";
            var ftsQuery = BuildSafeFtsQuery(_searchQuery);
            var hits = _store.Search(ftsQuery);
            var seen = new HashSet<Guid>();
            var allActive = _store.ListNotebooks(allActive: true).ToDictionary(n => n.Id);
            int count = 0;

            foreach (var hit in hits)
            {
                if (!seen.Add(hit.DocumentId)) continue;
                if (allActive.TryGetValue(hit.DocumentId, out var nb))
                {
                    int pageCount = string.IsNullOrWhiteSpace(hit.Snippet) ? GetCachedPageCount(nb.Id) : 0;
                    LibraryGrid.Items.Add(BuildNotebookCard(nb, hit.Snippet, pageCount, hit.PageIndex));
                    count++;
                }
            }

            // Fallback title substring match so short partial words also work smoothly
            foreach (var nb in allActive.Values)
            {
                if (seen.Contains(nb.Id)) continue;
                if (nb.Title.Contains(_searchQuery.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    LibraryGrid.Items.Add(BuildNotebookCard(nb, null, GetCachedPageCount(nb.Id)));
                    count++;
                }
            }

            ItemCountText.Text = $"· {count} result{(count == 1 ? "" : "s")}";
            EmptyStatePanel.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyStateTitle.Text = "No matching notebooks";
            EmptyStateHint.Visibility = Visibility.Collapsed;
            return;
        }

        int itemCount = 0;
        if (_activeSection == LibrarySection.Documents)
        {
            var folders = _store.ListFolders(_currentFolderId, trashOnly: false);
            var notebooks = _store.ListNotebooks(folderId: _currentFolderId);
            int pdfCount = 0;
            foreach (var nb in notebooks)
            {
                if (!string.IsNullOrWhiteSpace(nb.PdfPath)) pdfCount++;
            }

            SectionTitleText.Visibility = Visibility.Collapsed;
            ItemCountText.Text = folders.Count > 0
                ? $"{folders.Count} Folder{(folders.Count == 1 ? "" : "s")} · " +
                  $"{notebooks.Count} Notebook{(notebooks.Count == 1 ? "" : "s")} · " +
                  $"{pdfCount} PDF{(pdfCount == 1 ? "" : "s")}"
                : $"{notebooks.Count} Notebook{(notebooks.Count == 1 ? "" : "s")} · " +
                  $"{pdfCount} PDF{(pdfCount == 1 ? "" : "s")}";

            foreach (var f in folders)
            {
                int childCount = _store.ListFolders(f.Id, trashOnly: false).Count +
                                 _store.ListNotebooks(folderId: f.Id).Count;
                LibraryGrid.Items.Add(BuildFolderCard(f, inTrash: false, childCount));
                itemCount++;
            }
            foreach (var nb in notebooks)
            {
                LibraryGrid.Items.Add(BuildNotebookCard(nb, null, GetCachedPageCount(nb.Id)));
                itemCount++;
            }
        }
        else if (_activeSection == LibrarySection.Favorites)
        {
            SectionTitleText.Visibility = Visibility.Visible;
            SectionTitleText.Text = "Favorites";
            var favs = _store.ListNotebooks(favoritesOnly: true);
            foreach (var nb in favs)
            {
                LibraryGrid.Items.Add(BuildNotebookCard(nb, null, GetCachedPageCount(nb.Id)));
                itemCount++;
            }
            ItemCountText.Text = $"· {itemCount} item{(itemCount == 1 ? "" : "s")}";
        }
        else
        {
            SectionTitleText.Visibility = Visibility.Visible;
            SectionTitleText.Text = "Trash";
            var trashedFolders = _store.ListFolders(null, trashOnly: true);
            foreach (var f in trashedFolders)
            {
                LibraryGrid.Items.Add(BuildFolderCard(f, inTrash: true, 0));
                itemCount++;
            }
            var trashedNbs = _store.ListNotebooks(trashOnly: true);
            foreach (var nb in trashedNbs)
            {
                LibraryGrid.Items.Add(BuildNotebookCard(nb, null, GetCachedPageCount(nb.Id)));
                itemCount++;
            }
            ItemCountText.Text = $"· {itemCount} item{(itemCount == 1 ? "" : "s")}";
        }

        EmptyStatePanel.Visibility = itemCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyStateHint.Visibility = _activeSection == LibrarySection.Documents ? Visibility.Visible : Visibility.Collapsed;
        EmptyStateTitle.Text = _activeSection switch
        {
            LibrarySection.Favorites => "No favorites yet",
            LibrarySection.Trash => "Trash is empty",
            _ => "No notebooks yet"
        };
    }

    private void UpdateNavHighlight()
    {
        var activeBg = ThemeHelper.GetBrush(this, "AppSurfaceElevatedBrush");
        var activeBorder = ThemeHelper.GetBrush(this, "AppCardBorderBrush");
        var activeFg = ThemeHelper.GetBrush(this, "AppTextPrimaryBrush");
        var normalBg = ThemeHelper.GetClearBrush(this, "AppSurfaceElevatedBrush");
        var normalBorder = ThemeHelper.GetClearBrush(this, "AppCardBorderBrush");
        var normalFg = ThemeHelper.GetBrush(this, "AppTextSecondaryBrush");

        void ApplyNav(Button btn, bool active)
        {
            btn.Background = active ? activeBg : normalBg;
            btn.BorderBrush = active ? activeBorder : normalBorder;
            btn.Foreground = active ? activeFg : normalFg;
        }

        ApplyNav(NavDocuments, _activeSection == LibrarySection.Documents);
        ApplyNav(NavFavorites, _activeSection == LibrarySection.Favorites);
        ApplyNav(NavTrash, _activeSection == LibrarySection.Trash);
    }

    private void RebuildBreadcrumb()
    {
        BreadcrumbPanel.Children.Clear();
        if (_store == null || _activeSection != LibrarySection.Documents || !string.IsNullOrWhiteSpace(_searchQuery))
        {
            BreadcrumbPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var chain = _store.GetFolderBreadcrumb(_currentFolderId);
        if (chain.Count == 0)
        {
            BreadcrumbPanel.Visibility = Visibility.Collapsed;
            return;
        }

        BreadcrumbPanel.Visibility = Visibility.Visible;
        var rootBtn = new HyperlinkButton { Content = "Documents", Padding = new Thickness(4, 2, 4, 2) };
        rootBtn.Click += (_, _) => { _currentFolderId = null; Refresh(); };
        BreadcrumbPanel.Children.Add(rootBtn);

        foreach (var folder in chain)
        {
            BreadcrumbPanel.Children.Add(new TextBlock
            {
                Text = "›",
                Foreground = ThemeHelper.GetBrush(this, "AppTextMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center
            });
            var fId = folder.Id;
            var btn = new HyperlinkButton { Content = folder.Name, Padding = new Thickness(4, 2, 4, 2) };
            btn.Click += (_, _) => { _currentFolderId = fId; Refresh(); };
            BreadcrumbPanel.Children.Add(btn);
        }
    }

    private Border BuildFolderCard(FolderModel folder, bool inTrash, int childCount)
    {
        var card = new Border
        {
            Width = 200,
            Height = 146,
            Padding = new Thickness(12),
            CornerRadius = new CornerRadius(12),
            Background = ThemeHelper.GetBrush(this, "AppSurfaceSubtleBrush"),
            BorderBrush = ThemeHelper.GetBrush(this, "AppCardBorderBrush"),
            BorderThickness = new Thickness(1)
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var folderIcon = new FontIcon
        {
            Glyph = "\uE8B7",
            FontSize = 22,
            Foreground = ThemeHelper.GetBrush(this, "AppTextSecondaryBrush"),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };
        Grid.SetRow(folderIcon, 0);
        root.Children.Add(folderIcon);

        var footer = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Bottom };
        footer.Children.Add(new TextBlock
        {
            Text = folder.Name,
            FontWeight = FontWeights.SemiBold,
            FontSize = 14,
            Foreground = ThemeHelper.GetBrush(this, "AppTextPrimaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        footer.Children.Add(new TextBlock
        {
            Text = inTrash
                ? "Deleted Folder"
                : $"Folder · {childCount} item{(childCount == 1 ? "" : "s")}",
            FontSize = 12,
            Foreground = ThemeHelper.GetBrush(this, "AppTextSecondaryBrush")
        });
        Grid.SetRow(footer, 1);
        root.Children.Add(footer);

        card.Child = root;
        Motion.AddCardHover(card);

        if (!inTrash)
        {
            card.Tapped += (_, _) =>
            {
                _currentFolderId = folder.Id;
                Refresh();
            };
        }

        var menu = new MenuFlyout { MenuFlyoutPresenterStyle = ThemeHelper.GetStyle("UnifiedMenuFlyoutPresenterStyle") };
        if (!inTrash)
        {
            var openItem = new MenuFlyoutItem { Text = "Open Folder" };
            openItem.Click += (_, _) => { _currentFolderId = folder.Id; Refresh(); };
            menu.Items.Add(openItem);

            var renameItem = new MenuFlyoutItem { Text = "Rename..." };
            renameItem.Click += async (_, _) => await PromptRenameFolderAsync(folder);
            menu.Items.Add(renameItem);

            var delItem = new MenuFlyoutItem { Text = "Move to Trash" };
            delItem.Click += (_, _) =>
            {
                var trashedNotebooks = _store?.SoftDeleteFolder(folder.Id);
                if (trashedNotebooks != null)
                {
                    foreach (var nbId in trashedNotebooks)
                    {
                        NotebookTrashed?.Invoke(nbId);
                    }
                }
                Refresh();
            };
            menu.Items.Add(delItem);
        }
        else
        {
            var restoreItem = new MenuFlyoutItem { Text = "Restore Folder" };
            restoreItem.Click += (_, _) => { _store?.RestoreFolder(folder.Id); Refresh(); };
            menu.Items.Add(restoreItem);
        }
        card.ContextFlyout = menu;

        return card;
    }

    private Border BuildNotebookCard(NotebookModel nb, string? snippet, int pageCount, int? targetPageIndex = null)
    {
        var coverColor = ArgbToColor(nb.CoverColorArgb);
        var whiteColor = Colors.White;
        var softWhiteColor = Color.FromArgb(255, 230, 238, 246); // #E6EEF6
        var deepNavyColor = Color.FromArgb(255, 15, 23, 42);     // #0F172A
        var slateSubColor = Color.FromArgb(255, 51, 65, 85);     // #334155

        double whiteContrast = WcagContrastRatio(coverColor, whiteColor);
        double navyContrast = WcagContrastRatio(coverColor, deepNavyColor);
        bool lightCover = navyContrast > whiteContrast;
        double bestTitleContrast = lightCover ? navyContrast : whiteContrast;
        bool needsFooterScrim = bestTitleContrast < 4.5;

        var spineColor = Color.FromArgb(
            255,
            (byte)Math.Max(0, coverColor.R * (lightCover ? 0.90 : 0.80)),
            (byte)Math.Max(0, coverColor.G * (lightCover ? 0.90 : 0.80)),
            (byte)Math.Max(0, coverColor.B * (lightCover ? 0.90 : 0.80)));

        var titleBrush = new SolidColorBrush(lightCover ? deepNavyColor : whiteColor);
        Color chosenSubColor = lightCover
            ? (WcagContrastRatio(coverColor, slateSubColor) >= 4.5 ? slateSubColor : deepNavyColor)
            : (WcagContrastRatio(coverColor, softWhiteColor) >= 4.5 ? softWhiteColor : whiteColor);
        var subBrush = new SolidColorBrush(chosenSubColor);

        var card = new Border
        {
            Width = 200,
            Height = 146,
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(coverColor),
            BorderBrush = ThemeHelper.GetBrush(this, "AppCardBorderBrush"),
            BorderThickness = new Thickness(1)
        };

        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Subtle left binder-spine vertical accent bar
        var spine = new Border { Background = new SolidColorBrush(spineColor) };
        Grid.SetColumn(spine, 0);
        root.Children.Add(spine);

        var spineSeam = new Border
        {
            Background = new SolidColorBrush(lightCover
                ? Color.FromArgb(40, 15, 23, 42)
                : Color.FromArgb(45, 255, 255, 255))
        };
        Grid.SetColumn(spineSeam, 1);
        root.Children.Add(spineSeam);

        var contentHost = new Grid();
        Grid.SetColumn(contentHost, 2);
        if (needsFooterScrim)
        {
            var scrim = new Border
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                Height = 68,
                Background = new LinearGradientBrush
                {
                    StartPoint = new Windows.Foundation.Point(0, 0),
                    EndPoint = new Windows.Foundation.Point(0, 1),
                    GradientStops =
                    {
                        new GradientStop { Color = Colors.Transparent, Offset = 0.0 },
                        new GradientStop
                        {
                            Color = lightCover
                                ? Color.FromArgb(165, 255, 255, 255)
                                : Color.FromArgb(140, 0, 0, 0),
                            Offset = 1.0
                        }
                    }
                }
            };
            contentHost.Children.Add(scrim);
        }

        var contentGrid = new Grid { Padding = new Thickness(12) };
        contentHost.Children.Add(contentGrid);

        // Top-right badge & favorite star
        var topRight = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top
        };

        if (nb.PdfPath != null || nb.CanvasMode == CanvasMode.InfiniteCanvas)
        {
            var badgeText = nb.PdfPath != null ? "PDF" : "Infinite";
            var badgeBgColor = lightCover
                ? Color.FromArgb(24, 21, 34, 50)
                : Color.FromArgb(60, 0, 0, 0);
            var compositedBadgeBg = CompositeOver(badgeBgColor, coverColor);
            double badgeWhiteContrast = WcagContrastRatio(compositedBadgeBg, whiteColor);
            double badgeNavyContrast = WcagContrastRatio(compositedBadgeBg, deepNavyColor);
            if (Math.Max(badgeWhiteContrast, badgeNavyContrast) < 4.5)
            {
                badgeBgColor = lightCover
                    ? Color.FromArgb(215, 255, 255, 255)
                    : Color.FromArgb(165, 15, 23, 42);
                compositedBadgeBg = CompositeOver(badgeBgColor, coverColor);
                badgeWhiteContrast = WcagContrastRatio(compositedBadgeBg, whiteColor);
                badgeNavyContrast = WcagContrastRatio(compositedBadgeBg, deepNavyColor);
            }
            var badgeFgBrush = new SolidColorBrush(badgeNavyContrast > badgeWhiteContrast ? deepNavyColor : whiteColor);
            topRight.Children.Add(new Border
            {
                Background = new SolidColorBrush(badgeBgColor),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(8, 2, 8, 2),
                Child = new TextBlock
                {
                    Text = badgeText,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = badgeFgBrush
                }
            });
        }

        if (nb.IsFavorite)
        {
            topRight.Children.Add(new FontIcon
            {
                Glyph = "\uE735",
                FontSize = 14,
                Foreground = WcagContrastRatio(coverColor, FavoriteStarColor) >= 3.0
                    ? new SolidColorBrush(FavoriteStarColor)
                    : titleBrush,
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        contentGrid.Children.Add(topRight);

        // Bottom-left notebook title & page count
        var footer = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Bottom };
        footer.Children.Add(new TextBlock
        {
            Text = nb.Title,
            FontWeight = FontWeights.SemiBold,
            FontSize = 16,
            Foreground = titleBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        var subText = !string.IsNullOrWhiteSpace(snippet)
            ? snippet
            : $"{pageCount} page{(pageCount == 1 ? "" : "s")}";
        footer.Children.Add(new TextBlock
        {
            Text = subText,
            FontSize = 12,
            Foreground = subBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        contentGrid.Children.Add(footer);

        root.Children.Add(contentHost);
        card.Child = root;
        Motion.AddCardHover(card);

        if (!nb.IsDeleted)
        {
            var id = nb.Id;
            var hitPage = targetPageIndex;
            card.Tapped += (_, e) =>
            {
                e.Handled = true;
                DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
                {
                    if (hitPage.HasValue && OpenNotebookAtPageRequested != null)
                        OpenNotebookAtPageRequested.Invoke(id, hitPage.Value);
                    else
                        OpenNotebookRequested?.Invoke(id);
                });
            };
        }

        var menu = new MenuFlyout { MenuFlyoutPresenterStyle = ThemeHelper.GetStyle("UnifiedMenuFlyoutPresenterStyle") };
        if (!nb.IsDeleted)
        {
            var openItem = new MenuFlyoutItem { Text = "Open" };
            openItem.Click += (_, _) => OpenNotebookRequested?.Invoke(nb.Id);
            menu.Items.Add(openItem);

            var favItem = new MenuFlyoutItem { Text = nb.IsFavorite ? "Remove from Favorites" : "Add to Favorites" };
            favItem.Click += (_, _) => { _store?.SetNotebookFavorite(nb.Id, !nb.IsFavorite); Refresh(); };
            menu.Items.Add(favItem);

            var renameItem = new MenuFlyoutItem { Text = "Rename..." };
            renameItem.Click += async (_, _) => await PromptRenameNotebookAsync(nb);
            menu.Items.Add(renameItem);

            var exportItem = new MenuFlyoutItem { Text = "Export as .unotes..." };
            exportItem.Click += async (_, _) => await ExportNotebookAsUnotesAsync(nb);
            menu.Items.Add(exportItem);

            menu.Items.Add(new MenuFlyoutSeparator());

            var trashItem = new MenuFlyoutItem { Text = "Move to Trash" };
            trashItem.Click += (_, _) =>
            {
                _store?.SoftDeleteNotebook(nb.Id);
                NotebookTrashed?.Invoke(nb.Id);
                Refresh();
            };
            menu.Items.Add(trashItem);
        }
        else
        {
            var restoreItem = new MenuFlyoutItem { Text = "Restore Notebook" };
            restoreItem.Click += (_, _) => { _store?.RestoreNotebook(nb.Id); Refresh(); };
            menu.Items.Add(restoreItem);
        }
        card.ContextFlyout = menu;

        return card;
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        _searchQuery = LibrarySearchBox.Text ?? string.Empty;
        Refresh();
    }

    private void OnNavDocumentsClick(object sender, RoutedEventArgs e)
    {
        _activeSection = LibrarySection.Documents;
        LibrarySearchBox.Text = string.Empty;
        Refresh();
    }

    private void OnNavFavoritesClick(object sender, RoutedEventArgs e)
    {
        _activeSection = LibrarySection.Favorites;
        LibrarySearchBox.Text = string.Empty;
        Refresh();
    }

    private void OnNavTrashClick(object sender, RoutedEventArgs e)
    {
        _activeSection = LibrarySection.Trash;
        LibrarySearchBox.Text = string.Empty;
        Refresh();
    }

    private void OnEmptyTrashClick(object sender, RoutedEventArgs e)
    {
        _store?.EmptyTrash();
        Refresh();
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        SettingsRequested?.Invoke();
    }

    private void OnQuickNoteClick(object sender, RoutedEventArgs e)
    {
        if (_store == null) return;
        var folderId = _activeSection == LibrarySection.Documents ? _currentFolderId : null;
        var nb = new NotebookModel
        {
            Title = $"QuickNote {DateTime.Now:MMM d, HH:mm}",
            FolderId = folderId,
            PaperTemplate = _settings.DefaultPaperTemplate,
            PaperColor = _settings.DefaultPaperColor,
            PageSize = _settings.DefaultPageSize,
            CanvasMode = _settings.DefaultCanvasMode
        };
        var doc = _store.CreateNotebook(nb, initialPageCount: 1);
        Refresh();
        var quickNoteDocId = doc.Id;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => OpenNotebookRequested?.Invoke(quickNoteDocId));
    }

    private async void OnNewNotebookClick(object sender, RoutedEventArgs e)
    {
        if (_store == null || XamlRoot == null) return;

        var templates = Enum.GetValues<PaperTemplate>();
        var titleBox = new TextBox { Header = "Notebook Title", PlaceholderText = "e.g., Linear Algebra", Text = "Untitled Notebook" };
        var coverCombo = new ComboBox { Header = "Cover Color", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var (name, _) in CoverSwatches) coverCombo.Items.Add(name);
        coverCombo.SelectedIndex = 0;

        var templateCombo = new ComboBox
        {
            Header = "Paper Template",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = templates.Select(t => t.GetDisplayName()).ToArray(),
            SelectedIndex = Math.Max(0, Array.IndexOf(templates, _settings.DefaultPaperTemplate))
        };
        var paperColorCombo = new ComboBox
        {
            Header = "Paper Color",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = Enum.GetNames<PaperColor>(),
            SelectedIndex = (int)_settings.DefaultPaperColor
        };
        var pageSizeCombo = new ComboBox
        {
            Header = "Page Size",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = Enum.GetNames<PageSize>(),
            SelectedIndex = (int)_settings.DefaultPageSize
        };
        var landscapeSwitch = new ToggleSwitch { Header = "Orientation", OnContent = "Landscape", OffContent = "Portrait" };
        var canvasModeCombo = new ComboBox
        {
            Header = "Canvas Mode",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "Fixed Pages", "Infinite Canvas" },
            SelectedIndex = _settings.DefaultCanvasMode == CanvasMode.InfiniteCanvas ? 1 : 0
        };

        var panel = new StackPanel { Spacing = 12, MinWidth = 340 };
        panel.Children.Add(titleBox);
        panel.Children.Add(coverCombo);
        panel.Children.Add(templateCombo);
        panel.Children.Add(paperColorCombo);
        panel.Children.Add(pageSizeCombo);
        panel.Children.Add(landscapeSwitch);
        panel.Children.Add(canvasModeCombo);

        var scroll = new ScrollViewer
        {
            MaxHeight = 480,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 0, -16, 0),
            Padding = new Thickness(0, 0, 16, 0),
            Content = panel
        };

        var dialog = new ContentDialog
        {
            Title = "New Notebook",
            Content = scroll,
            PrimaryButtonText = "Create",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary
        };
        ThemeHelper.StyleDialog(dialog, this);

        titleBox.Loaded += (_, _) =>
        {
            titleBox.Focus(FocusState.Programmatic);
            titleBox.SelectAll();
        };
        dialog.Opened += (_, _) =>
        {
            titleBox.Focus(FocusState.Programmatic);
            titleBox.SelectAll();
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            var nb = new NotebookModel
            {
                Title = string.IsNullOrWhiteSpace(titleBox.Text) ? "Untitled Notebook" : titleBox.Text.Trim(),
                FolderId = _activeSection == LibrarySection.Documents ? _currentFolderId : null,
                CoverColorArgb = CoverSwatches[Math.Clamp(coverCombo.SelectedIndex, 0, CoverSwatches.Length - 1)].Argb,
                CoverStyle = NotebookCoverStyle.Minimal,
                PaperTemplate = templates[Math.Clamp(templateCombo.SelectedIndex, 0, templates.Length - 1)],
                PaperColor = (PaperColor)Math.Max(0, paperColorCombo.SelectedIndex),
                PageSize = (PageSize)Math.Max(0, pageSizeCombo.SelectedIndex),
                IsLandscape = landscapeSwitch.IsOn,
                CanvasMode = canvasModeCombo.SelectedIndex == 1 ? CanvasMode.InfiniteCanvas : CanvasMode.FixedPages,
                ScrollDirection = ScrollDirection.Vertical
            };

            var doc = _store.CreateNotebook(nb, initialPageCount: 1);
            Refresh();
            var docId = doc.Id;
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => OpenNotebookRequested?.Invoke(docId));
        }
    }

    private async void OnNewFolderClick(object sender, RoutedEventArgs e)
    {
        if (_store == null || XamlRoot == null) return;
        var nameBox = new TextBox { Header = "Folder Name", PlaceholderText = "e.g., Fall Term" };
        var dialog = new ContentDialog
        {
            Title = "New Folder",
            Content = nameBox,
            PrimaryButtonText = "Create",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary
        };
        ThemeHelper.StyleDialog(dialog, this);
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(nameBox.Text))
        {
            _activeSection = LibrarySection.Documents;
            _store.CreateFolder(nameBox.Text.Trim(), _currentFolderId);
            Refresh();
        }
    }

    private async void OnImportPdfClick(object sender, RoutedEventArgs e)
    {
        if (_store == null || _hostWindow == null) return;

        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".pdf");
        var hwnd = WindowNative.GetWindowHandle(_hostWindow);
        InitializeWithWindow.Initialize(picker, hwnd);

        var file = await picker.PickSingleFileAsync();
        if (file == null) return;

        int pageCount = 1;
        string? firstPageText = null;
        try
        {
            using var pdf = new PdfService();
            var info = await pdf.OpenAsync(file.Path);
            pageCount = Math.Max(1, info.PageCount);
            if (info.PageCount > 0)
            {
                var pt = await pdf.ExtractPageTextAsync(0);
                firstPageText = pt.Text;
            }
        }
        catch
        {
            // Fall back to 1 page if PDF metadata extraction fails
        }

        var nb = new NotebookModel
        {
            Title = Path.GetFileNameWithoutExtension(file.Name),
            FolderId = _activeSection == LibrarySection.Documents ? _currentFolderId : null,
            CoverColorArgb = 0xFFDC2626,
            CoverStyle = NotebookCoverStyle.Academic,
            PaperTemplate = PaperTemplate.Blank,
            PaperColor = PaperColor.White,
            PdfPath = file.Path
        };
        var doc = _store.CreateNotebook(nb, initialPageCount: Math.Min(pageCount, 50));
        if (!string.IsNullOrWhiteSpace(firstPageText))
        {
            _store.IndexSearchText(doc.Id, 0, doc.Title, firstPageText);
        }
        Refresh();
        var pdfDocId = doc.Id;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => OpenNotebookRequested?.Invoke(pdfDocId));
    }

    private async void OnImportUnotesClick(object sender, RoutedEventArgs e)
    {
        if (_store == null || _hostWindow == null) return;

        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".unotes");
        var hwnd = WindowNative.GetWindowHandle(_hostWindow);
        InitializeWithWindow.Initialize(picker, hwnd);

        var file = await picker.PickSingleFileAsync();
        if (file == null) return;

        var folderId = _activeSection == LibrarySection.Documents ? _currentFolderId : null;
        SetLoadingOverlay(true, "Importing note...");
        try
        {
            var result = await Task.Run(() => UnotesPackageService.ImportNotebook(_store, file.Path, folderId));
            Refresh(force: true);
            var importedId = result.Notebook.Id;
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => OpenNotebookRequested?.Invoke(importedId));
        }
        catch (Exception ex)
        {
            SetLoadingOverlay(false);
            await ShowMessageDialogAsync("Unable to Import .unotes File", ex.Message);
        }
        finally
        {
            SetLoadingOverlay(false);
        }
    }

    private void SetLoadingOverlay(bool visible, string? message = null)
    {
        if (!string.IsNullOrEmpty(message))
        {
            LibraryLoadingText.Text = message;
        }
        LibraryLoadingRing.IsActive = visible;
        LibraryLoadingOverlay.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task ExportNotebookAsUnotesAsync(NotebookModel nb)
    {
        if (_store == null || _hostWindow == null) return;

        var picker = new FileSavePicker
        {
            SuggestedFileName = SanitizeFileName(nb.Title)
        };
        picker.FileTypeChoices.Add("uNotes Notebook", new List<string> { ".unotes" });
        var hwnd = WindowNative.GetWindowHandle(_hostWindow);
        InitializeWithWindow.Initialize(picker, hwnd);

        var file = await picker.PickSaveFileAsync();
        if (file == null) return;

        try
        {
            var result = await Task.Run(() => UnotesPackageService.ExportNotebook(_store, nb.Id, file.Path));
            double kb = result.FileSizeBytes / 1024.0;
            string sizeLabel = kb >= 1024.0 ? $"{kb / 1024.0:F2} MB" : $"{kb:F1} KB";
            await ShowMessageDialogAsync(
                "Export Complete",
                $"Exported \"{nb.Title}\" ({result.PageCount} page{(result.PageCount == 1 ? "" : "s")}, {sizeLabel}) to:\n{result.OutputPath}");
        }
        catch (Exception ex)
        {
            await ShowMessageDialogAsync("Unable to Export .unotes File", ex.Message);
        }
    }

    private async Task ShowMessageDialogAsync(string title, string message)
    {
        if (XamlRoot == null) return;
        var dlg = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "OK"
        };
        ThemeHelper.StyleDialog(dlg, this);
        await dlg.ShowAsync();
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string((name ?? "Notebook").Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "Notebook" : cleaned;
    }

    private async Task PromptRenameNotebookAsync(NotebookModel nb)
    {
        if (_store == null || XamlRoot == null) return;
        var box = new TextBox { Header = "New Name", Text = nb.Title };
        var dlg = new ContentDialog
        {
            Title = "Rename Notebook",
            Content = box,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary
        };
        ThemeHelper.StyleDialog(dlg, this);
        if (await dlg.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(box.Text))
        {
            _store.RenameNotebook(nb.Id, box.Text.Trim());
            Refresh();
        }
    }

    private async Task PromptRenameFolderAsync(FolderModel folder)
    {
        if (_store == null || XamlRoot == null) return;
        var box = new TextBox { Header = "New Folder Name", Text = folder.Name };
        var dlg = new ContentDialog
        {
            Title = "Rename Folder",
            Content = box,
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary
        };
        ThemeHelper.StyleDialog(dlg, this);
        if (await dlg.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(box.Text))
        {
            _store.RenameFolder(folder.Id, box.Text.Trim());
            Refresh();
        }
    }

    private static string BuildSafeFtsQuery(string raw)
    {
        var tokens = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => t.Replace("\"", string.Empty))
            .Where(t => t.Length > 0)
            .Select(t => $"\"{t}\"*");
        return string.Join(" ", tokens);
    }

    private int GetCachedPageCount(Guid notebookId)
    {
        if (_store == null) return 0;
        long ver = _store.LibraryVersion;
        if (!ReferenceEquals(_cachedPageCountsStore, _store) || _cachedPageCountsVersion != ver)
        {
            _cachedPageCounts.Clear();
            _cachedPageCountsStore = _store;
            _cachedPageCountsVersion = ver;
        }
        if (!_cachedPageCounts.TryGetValue(notebookId, out int count))
        {
            count = _store.GetPageCount(notebookId);
            _cachedPageCounts[notebookId] = count;
        }
        return count;
    }

    private static Color CompositeOver(Color fg, Color bg)
    {
        double a = fg.A / 255.0;
        byte r = (byte)Math.Clamp(Math.Round(fg.R * a + bg.R * (1.0 - a)), 0, 255);
        byte g = (byte)Math.Clamp(Math.Round(fg.G * a + bg.G * (1.0 - a)), 0, 255);
        byte b = (byte)Math.Clamp(Math.Round(fg.B * a + bg.B * (1.0 - a)), 0, 255);
        return Color.FromArgb(255, r, g, b);
    }

    private static double RelativeLuminance(Color c)
    {
        static double Linearize(byte channel)
        {
            double s = channel / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linearize(c.R) + 0.7152 * Linearize(c.G) + 0.0722 * Linearize(c.B);
    }

    private static double WcagContrastRatio(Color a, Color b)
    {
        double la = RelativeLuminance(a);
        double lb = RelativeLuminance(b);
        double lighter = Math.Max(la, lb);
        double darker = Math.Min(la, lb);
        return (lighter + 0.05) / (darker + 0.05);
    }

    // Covers keep their color in both themes, so the star is checked against the cover, not the theme.
    private static readonly Color FavoriteStarColor = Color.FromArgb(255, 250, 204, 21); // #FACC15

    private static Color ArgbToColor(uint argb) => Color.FromArgb(
        (byte)((argb >> 24) & 0xFF),
        (byte)((argb >> 16) & 0xFF),
        (byte)((argb >> 8) & 0xFF),
        (byte)(argb & 0xFF));
}
