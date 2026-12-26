using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;

namespace UNotes.App.Controls;

/// <summary>
/// Grid host that exposes a horizontal resize (SizeWestEast) cursor for the Split View divider.
/// </summary>
public sealed class SplitterHost : Grid
{
    public SplitterHost()
    {
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
    }
}
