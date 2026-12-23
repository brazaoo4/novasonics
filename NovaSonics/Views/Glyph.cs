using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using Control = System.Windows.Controls.Control;
using Pen = System.Windows.Media.Pen;

namespace NovaSonics.Views;

// Paths from the Console artwork, in its 24 × 24 view box. Share the frozen
// geometry, but inherit the color of the button, strip or menu item.
public sealed class Glyph : Control
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(string), typeof(Glyph), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public string? Kind
    {
        get => (string?)GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    private static Geometry Path(string data)
    {
        var path = Geometry.Parse(data);
        path.Freeze();
        return path;
    }

    private static readonly Dictionary<string, Geometry> Paths = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Mixer"] = Path("M5 3v3m0 4v11m7-18v10m0 4v4m7-18v5m0 4v9 M2.5 6h5v4h-5z M9.5 13h5v4h-5z M16.5 8h5v4h-5z"),
        ["Devices"] = Path("M5 3h4q2 0 2 2v14q0 2-2 2H5q-2 0-2-2V5q0-2 2-2z M5.2 15.5a1.8 1.8 0 1 0 3.6 0 1.8 1.8 0 1 0-3.6 0M7 7h.01M14 4h5a2 2 0 0 1 2 2v12a2 2 0 0 1-2 2h-5m1-5a1.8 1.8 0 1 0 3.6 0 1.8 1.8 0 1 0-3.6 0M17 8h.01"),
        ["Equalizer"] = Path("M2.5 10v4M7.25 6v12M12 3v18m4.75-13v8m4.75-6v4"),
        ["Settings"] = Path("M9.7 2l-.6 2.4-2 .99-2.3-.76-2.4 4.1 1.9 1.7v3.14l-1.9 1.7 2.4 4.1 2.3-.76 2 .99.6 2.4h4.6l.6-2.4 2-.99 2.3.76 2.4-4.1-1.9-1.7v-3.14l1.9-1.7-2.4-4.1-2.3.76-2-.99-.6-2.4z M8.5 12a3.5 3.5 0 1 0 7 0 3.5 3.5 0 1 0-7 0"),
        ["Headphones"] = Path("M3 15v-3a9 9 0 0 1 18 0v3 M5 12h1.5q2 0 2 2v4.5q0 2-2 2H5q-2 0-2-2V14q0-2 2-2z M17.5 12H19q2 0 2 2v4.5q0 2-2 2h-1.5q-2 0-2-2V14q0-2 2-2z"),
        ["Master"] = Path("M3 9h4l5-4v14l-5-4H3zm13-1a6 6 0 0 1 0 8m2.8-11.2a10 10 0 0 1 0 14.4"),
        ["Game"] = Path("M7.2 5.3c-2.6.1-3.7 1.9-4.4 5L1.5 17c-.5 3.1 2.5 4 4.4 2.1l2.5-2.9h7.2l2.5 2.9c1.9 1.9 4.9 1 4.4-2.1l-1.3-6.7c-.7-3.1-1.8-4.9-4.4-5C15 5.3 14 6 12 6s-3-.7-4.8-.7ZM5.2 11h4m-2-2v4 M15.5 11.8h.3 M18 9.6h.3"),
        ["Media"] = Path("M8.5 17.5V6L20 3.5V15M8.5 9.5 20 7 M2.5 18a3 2.5 0 1 0 6 0 3 2.5 0 1 0-6 0 M14 15.5a3 2.5 0 1 0 6 0 3 2.5 0 1 0-6 0"),
        ["Chat"] = Path("M21.5 11.6a9.5 8.6 0 0 1-9.5 8.6 11 11 0 0 1-4.2-.8L3 21l1.5-4.4a8 8 0 0 1-2-5A9.5 8.6 0 1 1 21.5 11.6Z M8 12h.01m4 0h.01m4 0h.01"),
        ["Mic"] = Path("M8.5 5.5a3.5 3.5 0 0 1 7 0v6a3.5 3.5 0 0 1-7 0z M5 11.5a7 7 0 1 0 14 0M12 19v3m-3 0h6"),
        ["Mute"] = Path("M3 9h4l5-4v14l-5-4H3zm13 .5 5 5m0-5-5 5"),
        ["MicOff"] = Path("M8.5 4a3.5 3.5 0 0 1 7 1v6m-7-2.5V11a3.5 3.5 0 0 0 5 3M5 11.5a7 7 0 0 0 11.2 5.6M19 11.5a7 7 0 0 1-.6 2.8M12 19v3m-3 0h6M2 2l20 20"),
        ["Chevron"] = Path("M6 9l6 6 6-6"),
        ["ExpandApps"] = Path("M6 12l6-6 6 6M6 18l6-6 6 6"),
        ["CollapseApps"] = Path("M6 6l6 6 6-6M6 12l6 6 6-6"),
        ["Right"] = Path("M9 6l6 6-6 6"),
        ["Down"] = Path("M12 4v16m-7-7 7 7 7-7"),
        ["Up"] = Path("M12 20V4m-7 7 7-7 7 7"),
        ["Reset"] = Path("M3.3 10a8.8 8.8 0 1 1 1 7M3 4v6h6"),
        ["Plus"] = Path("M12 5v14M5 12h14"),
        ["Close"] = Path("M6 6l12 12M6 18 18 6"),
        ["Minimize"] = Path("M5 12H19"),
        ["Maximize"] = Path("M5 5h14v14H5Z"),
        ["Restore"] = Path("M5 8H16V19H5Z M8 8V5H19V16H16"),
        ["Check"] = Path("M4 12l5 5L20 6"),
        ["Saved"] = Path("M7.5 12l3 3 6-6 M2.5 12a9.5 9.5 0 1 0 19 0 9.5 9.5 0 1 0-19 0"),
        ["Grip"] = Path("M9 5h.01M9 12h.01M9 19h.01M15 5h.01M15 12h.01M15 19h.01"),
        ["More"] = Path("M5 12h.01M12 12h.01M19 12h.01"),
        ["Routing"] = Path("M2 9h6v6H2z M16 3h6v6h-6z M16 15h6v6h-6z M8 12h4m4-6h-2a2 2 0 0 0-2 2v8a2 2 0 0 0 2 2h2"),
        ["Monitor"] = Path("M2 4h20v13H2z M12 17v4m-4 0h8"),
        ["Keyboard"] = Path("M2 5h20v14H2z M6 9h.01M10 9h.01M14 9h.01M18 9h.01M6 12h.01M10 12h.01M14 12h.01M18 12h.01M8 15h8"),
        ["Bell"] = Path("M5.5 9a6.5 6.5 0 0 1 13 0c0 5 2.5 6 2.5 8H3c0-2 2.5-3 2.5-8ZM10 21h4"),
        ["Sliders"] = Path("M3 7h4m5 0h9M3 17h9m5 0h4 M7 7a2.5 2.5 0 1 0 5 0 2.5 2.5 0 1 0-5 0 M12 17a2.5 2.5 0 1 0 5 0 2.5 2.5 0 1 0-5 0"),
        ["App"] = Path("M3 3h7v7H3z M14 3h7v7h-7z M3 14h7v7H3z M14 14h7v7h-7z"),
        ["Charge"] = Path("M14 2 5 14h6l-1 8 9-12h-6z")
    };

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (Kind == null || !Paths.TryGetValue(Kind, out var path)) return;
        var pen = new Pen(Foreground, Kind is "Grip" or "More" ? 3 : 1.85)
        {
            StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round
        };
        drawingContext.PushTransform(new ScaleTransform(ActualWidth / 24, ActualHeight / 24));
        drawingContext.DrawGeometry(null, pen, path);
        drawingContext.Pop();
    }
}
