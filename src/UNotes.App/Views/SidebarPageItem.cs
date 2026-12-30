using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using UNotes.Core.Model;
using Windows.UI;

namespace UNotes.App.Views;

/// <summary>
/// Lightweight view-model item for the virtualized left page sidebar <see cref="Microsoft.UI.Xaml.Controls.ListView"/>.
/// Raising <see cref="PropertyChanged"/> updates only the changed card in O(1) without rebuilding the list.
/// </summary>
public sealed class SidebarPageItem : INotifyPropertyChanged
{
    private bool _isCurrent;
    private bool _isBookmarked;
    private ImageSource? _thumbnail;
    private Brush _cardBackground;
    private Brush _cardBorderBrush;
    private Brush _bookmarkForeground;
    private int _renderedThumbnailVersion = -1;

    public Guid PageId { get; }
    public int PageIndex { get; }
    public int TotalPages { get; }
    public PaperColor PaperColor { get; }
    public PaperTemplate Template { get; }
    public int RotationDegrees { get; }
    public string PageNumberText => $"Page {PageIndex + 1}";
    public Brush PaperBackgroundBrush { get; }

    public bool CanMoveUp => PageIndex > 0;
    public bool CanMoveDown => PageIndex < TotalPages - 1;
    public bool CanDelete => TotalPages > 1;
    public Visibility MoveUpVisibility => CanMoveUp ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MoveDownVisibility => CanMoveDown ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DeleteVisibility => CanDelete ? Visibility.Visible : Visibility.Collapsed;

    public string BookmarkGlyph => _isBookmarked ? "★" : "☆";
    public Visibility PlaceholderVisibility => _thumbnail == null ? Visibility.Visible : Visibility.Collapsed;

    public int RenderedThumbnailVersion
    {
        get => _renderedThumbnailVersion;
        set => _renderedThumbnailVersion = value;
    }

    public bool IsCurrent
    {
        get => _isCurrent;
        set
        {
            if (_isCurrent == value) return;
            _isCurrent = value;
            OnPropertyChanged();
        }
    }

    public bool IsBookmarked
    {
        get => _isBookmarked;
        set
        {
            if (_isBookmarked == value) return;
            _isBookmarked = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(BookmarkGlyph));
        }
    }

    public Brush CardBackground
    {
        get => _cardBackground;
        set
        {
            if (ReferenceEquals(_cardBackground, value)) return;
            _cardBackground = value;
            OnPropertyChanged();
        }
    }

    public Brush CardBorderBrush
    {
        get => _cardBorderBrush;
        set
        {
            if (ReferenceEquals(_cardBorderBrush, value)) return;
            _cardBorderBrush = value;
            OnPropertyChanged();
        }
    }

    public Brush BookmarkForeground
    {
        get => _bookmarkForeground;
        set
        {
            if (ReferenceEquals(_bookmarkForeground, value)) return;
            _bookmarkForeground = value;
            OnPropertyChanged();
        }
    }

    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (ReferenceEquals(_thumbnail, value)) return;
            _thumbnail = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(PlaceholderVisibility));
        }
    }

    public SidebarPageItem(
        PageModel page,
        int totalPages,
        bool isCurrent,
        Brush paperBackgroundBrush,
        Brush cardBackground,
        Brush cardBorderBrush,
        Brush bookmarkForeground)
    {
        PageId = page.PageId;
        PageIndex = page.PageIndex;
        TotalPages = totalPages;
        PaperColor = page.PaperColor;
        Template = page.Template;
        RotationDegrees = page.RotationDegrees;
        _isCurrent = isCurrent;
        _isBookmarked = page.IsBookmarked;
        PaperBackgroundBrush = paperBackgroundBrush;
        _cardBackground = cardBackground;
        _cardBorderBrush = cardBorderBrush;
        _bookmarkForeground = bookmarkForeground;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
