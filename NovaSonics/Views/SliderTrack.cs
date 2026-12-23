using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace NovaSonics.Views;

// A press on the rail grabs the center of the handle. A press on the handle
// itself stays with Thumb, which preserves the original grab offset.
public sealed class SliderTrack : Track
{
    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseLeftButtonDown(e);
        if (e.Handled || Thumb is not { IsMouseOver: false, IsDragging: false } thumb) return;
        e.Handled = true;
        if (TemplatedParent is UIElement { Focusable: true, IsKeyboardFocusWithin: false } slider)
            slider.Focus();

        // Use Slider's native drag path for orientation, bounds and tick snapping.
        var point = e.GetPosition(thumb);
        thumb.RaiseEvent(new DragDeltaEventArgs(point.X - thumb.ActualWidth / 2, point.Y - thumb.ActualHeight / 2));

        // Thumb records the grab offset when it captures the mouse. Arrange it
        // at the new value first so the next move continues from that position.
        UpdateLayout();
        thumb.RaiseEvent(new MouseButtonEventArgs(e.MouseDevice, e.Timestamp, MouseButton.Left, e.StylusDevice)
        {
            RoutedEvent = MouseLeftButtonDownEvent
        });
    }
}
