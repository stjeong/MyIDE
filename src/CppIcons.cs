using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace MyIDE;

// The icons of C and C++ files in the explorer, drawn here: what the shell shows for them depends
// on the programs installed, and without Visual Studio it is the blank page of an unknown file.
internal static class CppIcons
{
    private static readonly ImageSource source = Draw("C", Color.FromRgb(0x2F, 0x7F, 0xD0), plus: true);
    private static readonly ImageSource plain = Draw("C", Color.FromRgb(0x2F, 0x7F, 0xD0), plus: false);
    private static readonly ImageSource header = Draw("H", Color.FromRgb(0x8E, 0x5B, 0xD6), plus: false);

    // null for an extension that is neither a source nor a header of C or C++.
    public static ImageSource? Of(string extension) => extension.ToLowerInvariant() switch
    {
        ".cpp" or ".cc" or ".cxx" or ".c++" or ".ixx" or ".cppm" => source,
        ".c" => plain,
        ".h" or ".hpp" or ".hxx" or ".hh" or ".inl" or ".ipp" => header,
        _ => null
    };

    // A square of the colour with the letter in white, and for C++ the two plus signs beside it.
    private static ImageSource Draw(string letter, Color color, bool plus)
    {
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(new SolidColorBrush(color), null, new RectangleGeometry(new Rect(0, 0, 16, 16), 3, 3)));
        var text = new FormattedText(letter, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
            plus ? 10.5 : 12, Brushes.White, 1.0);
        var shape = text.BuildGeometry(new Point(0, 0));
        var bounds = shape.Bounds;
        // The letter in the middle; with the plus signs, at the left of them.
        var left = plus ? 1.2 : (16 - bounds.Width) / 2;
        shape.Transform = new TranslateTransform(left - bounds.Left, (16 - bounds.Height) / 2 - bounds.Top);
        group.Children.Add(new GeometryDrawing(Brushes.White, null, shape));
        if (plus)
        {
            var signs = new GeometryGroup();
            foreach (var x in new[] { 9.7, 13.4 })
            {
                signs.Children.Add(new LineGeometry(new Point(x - 1.5, 8), new Point(x + 1.5, 8)));
                signs.Children.Add(new LineGeometry(new Point(x, 6.5), new Point(x, 9.5)));
            }
            group.Children.Add(new GeometryDrawing(null, new Pen(Brushes.White, 1.1), signs));
        }
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }
}
