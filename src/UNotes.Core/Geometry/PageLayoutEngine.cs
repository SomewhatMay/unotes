using UNotes.Core.Model;

namespace UNotes.Core.Geometry;

public readonly record struct PageLayoutRect(int PageIndex, Guid PageId, RectD WorldRect);

/// <summary>
/// Computes multi-page world rectangles for fixed-page notebooks in Vertical continuous scroll
/// (stacked with 24-DIP gap) and Horizontal single-page flip mode (side-by-side with 48-DIP gap),
/// plus WorldToPage(wx, wy) lookup.
/// </summary>
public sealed class PageLayoutEngine
{
    public const double VerticalPageGapDip = 24.0;
    public const double HorizontalPageGapDip = 48.0;

    private readonly List<PageLayoutRect> _layouts = new();
    private RectD _totalBounds = RectD.Empty;

    public ScrollDirection ScrollDirection { get; private set; } = ScrollDirection.Vertical;
    public IReadOnlyList<PageLayoutRect> Layouts => _layouts;
    public RectD TotalBounds => _totalBounds;

    public void UpdateLayout(IReadOnlyList<PageModel> pages, ScrollDirection scrollDirection)
    {
        ScrollDirection = scrollDirection;
        _layouts.Clear();
        _totalBounds = RectD.Empty;

        if (pages.Count == 0) return;

        double cursor = 0.0;
        double maxWidth = 0.0;
        double maxHeight = 0.0;
        for (int i = 0; i < pages.Count; i++)
        {
            maxWidth = Math.Max(maxWidth, pages[i].EffectiveWidth);
            maxHeight = Math.Max(maxHeight, pages[i].EffectiveHeight);
        }

        for (int i = 0; i < pages.Count; i++)
        {
            var p = pages[i];
            double w = p.EffectiveWidth;
            double h = p.EffectiveHeight;

            RectD rect;
            if (scrollDirection == ScrollDirection.Vertical)
            {
                // Center narrower pages horizontally relative to maxWidth (first page starts at X=0 when uniform)
                double x = (maxWidth - w) * 0.5;
                double y = cursor;
                rect = new RectD(x, y, w, h);
                cursor += h + VerticalPageGapDip;
            }
            else
            {
                double x = cursor;
                double y = (maxHeight - h) * 0.5;
                rect = new RectD(x, y, w, h);
                cursor += w + HorizontalPageGapDip;
            }

            _layouts.Add(new PageLayoutRect(p.PageIndex, p.PageId, rect));
            _totalBounds = _totalBounds.IsEmpty ? rect : _totalBounds.Union(rect);
        }
    }

    public RectD GetPageRect(int pageIndex)
    {
        for (int i = 0; i < _layouts.Count; i++)
        {
            if (_layouts[i].PageIndex == pageIndex)
                return _layouts[i].WorldRect;
        }
        return _layouts.Count > 0 ? _layouts[0].WorldRect : new RectD(0, 0, 794, 1123);
    }

    /// <summary>
    /// Returns the page index containing (wx, wy), or the nearest page index if in a gap/margin.
    /// </summary>
    public int WorldToPage(double wx, double wy)
    {
        if (_layouts.Count == 0) return 0;

        for (int i = 0; i < _layouts.Count; i++)
        {
            if (_layouts[i].WorldRect.Contains(wx, wy))
                return _layouts[i].PageIndex;
        }

        // Nearest page by squared distance to page rect
        int bestPage = _layouts[0].PageIndex;
        double bestDistSq = double.PositiveInfinity;
        for (int i = 0; i < _layouts.Count; i++)
        {
            var r = _layouts[i].WorldRect;
            double cx = Math.Clamp(wx, r.MinX, r.MaxX);
            double cy = Math.Clamp(wy, r.MinY, r.MaxY);
            double dx = wx - cx;
            double dy = wy - cy;
            double dSq = dx * dx + dy * dy;
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                bestPage = _layouts[i].PageIndex;
            }
        }
        return bestPage;
    }
}
