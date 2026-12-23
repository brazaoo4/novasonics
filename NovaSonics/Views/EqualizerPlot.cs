using System.Windows;
using System.Windows.Media;
using NovaSonics.ViewModels;
using Pen = System.Windows.Media.Pen;

namespace NovaSonics.Views;

// Draw only when a slider value or the plot size changes. The sliders above
// the drawing retain native focus, range automation and keyboard support.
public sealed class EqualizerPlot : FrameworkElement
{
    private static readonly Pen GridLine = new(new SolidColorBrush(Color.FromRgb(40, 45, 54)), 1);
    private static readonly Pen Center = new(new SolidColorBrush(Color.FromRgb(72, 81, 92)), 1);
    private static readonly Pen Stroke = new(new SolidColorBrush(Color.FromRgb(81, 228, 230)), 2.5);
    private static readonly LinearGradientBrush Fill = new(
        Color.FromArgb(52, 81, 228, 230), Color.FromArgb(0, 81, 228, 230), 90);

    static EqualizerPlot()
    {
        GridLine.Freeze();
        Center.Freeze();
        Stroke.Freeze();
        Fill.Freeze();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (DataContext is not EqualizerViewModel vm || vm.Bands.Count == 0) return;
        double width = ActualWidth, height = ActualHeight, step = width / vm.Bands.Count;
        for (int i = 0; i <= 4; i++)
        {
            double y = height * i / 4;
            drawingContext.DrawLine(i == 2 ? Center : GridLine, new Point(0, y), new Point(width, y));
        }

        double Level(int i) => height * (10 - vm.Bands[i].GainDb) / 20;
        var curve = new StreamGeometry();
        using (var context = curve.Open())
        {
            context.BeginFigure(new Point(0, height), true, false);
            context.LineTo(new Point(0, Level(0)), false, false);
            for (int i = 0; i < vm.Bands.Count; i++)
            {
                double x = step * (i + .5);
                drawingContext.DrawLine(GridLine, new Point(x, 0), new Point(x, height));
                var point = new Point(x, Level(i));
                if (i == 0) context.LineTo(point, true, true);
                else
                {
                    double start = Level(i - 1);
                    double before = Level(System.Math.Max(0, i - 2));
                    double after = Level(System.Math.Min(vm.Bands.Count - 1, i + 1));
                    context.BezierTo(new Point(x - step * 2 / 3, start + (point.Y - before) / 6),
                        new Point(x - step / 3, point.Y - (after - start) / 6), point, true, true);
                }
            }
            context.LineTo(new Point(width, Level(vm.Bands.Count - 1)), true, true);
            context.LineTo(new Point(width, height), false, false);
        }
        curve.Freeze();
        drawingContext.DrawGeometry(Fill, Stroke, curve);
    }
}
