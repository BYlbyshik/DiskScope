using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace DiskScope;

public sealed class TreemapView : FrameworkElement
{
    internal sealed record Tile(DiskItem? Item, long Size, int Count)
    {
        public string Name => Item?.Name ?? $"Остальные ({Count:N0})";
    }

    private sealed record Cell(Tile Tile, Rect Bounds);


    private sealed record TileStyle(Brush Fill, Pen Edge, Brush Accent);

    private const int TileLimit = 96;
    private static readonly TileStyle[] Palette = [
        Colors("#424C91", "#2B365F", "#BDC8FF"), Colors("#305A83", "#243951", "#B6DCFF"),
        Colors("#63497C", "#45335F", "#E0C6FF"), Colors("#316D70", "#234950", "#B0F0E7"),
        Colors("#714960", "#4A304D", "#F8BBD9"), Colors("#426C58", "#294A43", "#BAEED2"),
        Colors("#79593F", "#4D3D3B", "#FAD1A5"), Colors("#3F61A0", "#2A3D68", "#CEDAFF"),
        Colors("#345F8B", "#233F62", "#B9DCFA"), Colors("#594484", "#3B3159", "#DCD0FF"),
        Colors("#6E4E76", "#433659", "#EDC8F6"), Colors("#546A56", "#3A4B43", "#D5EAC3")
    ];
    private static readonly TileStyle Remainder = Colors("#2E3A52", "#242D41", "#C0CADF");
    private static readonly Brush LabelBrush = ColorBrush("#F6F7FF");
    private static readonly Brush IconBackground = ColorBrush("#23E8ECFF");
    private static readonly Typeface LabelFont = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface SizeFont = new("Segoe UI");
    private static readonly Geometry FolderIcon = Icon("M 1.5,4.5 H 6.8 L 8.5,6.5 H 14.5 V 12.5 H 1.5 Z");
    private static readonly Geometry FileIcon = Icon("M 3,1.5 H 9 L 13,5.5 V 14.5 H 3 Z M 9,1.5 V 5.5 H 13");
    private static readonly Pen IconPen = Outline("#DAE2FF", 1.1);
    private static readonly Pen SelectionPen = Outline("#DFE3FF", 2);
    private static readonly Pen HoverPen = Outline("#BBCAFF", 1.4);

    private Tile[] tiles = [];
    private readonly List<Cell> cells = [];
    private DiskItem? selected;
    private Cell? hovered;
    private DrawingGroup? cachedMap;
    private double cachedDpi;
    private double totalBytes;

    internal event Action<DiskItem, bool>? ItemClicked;
    internal event Action<DiskItem>? ItemMenuRequested;

    internal DiskItem? Selected
    {
        get => selected;
        set
        {
            if (selected == value)
                return;
            selected = value;
            InvalidateVisual();
        }
    }

    internal static Tile[] CreateData(DiskItem folder)
    {
        if (folder.Children is not { Count: > 0 } children)
            return [];

        var largest = new PriorityQueue<DiskItem, long>(TileLimit);
        int positiveCount = 0;
        foreach (DiskItem item in children)
        {
            if (item.Size <= 0)
                continue;
            positiveCount++;
            if (largest.Count < TileLimit)
                largest.Enqueue(item, item.Size);
            else
                largest.EnqueueDequeue(item, item.Size);
        }

        var visible = largest.UnorderedItems
            .Select(pair => new Tile(pair.Element, pair.Priority, 1)).ToList();
        if (positiveCount > visible.Count)
            visible.Add(new(null, folder.Size - visible.Sum(tile => tile.Size), positiveCount - visible.Count));
        return visible.OrderByDescending(tile => tile.Size)
            .ThenBy(tile => tile.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal void SetData(Tile[] items)
    {
        tiles = items;
        Reflow();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Reflow();
    }

    private void Reflow()
    {
        cells.Clear();
        cachedMap = null;
        hovered = null;
        ToolTip = null;
        Cursor = Cursors.Arrow;

        double width = ActualWidth, height = ActualHeight;
        if (tiles.Length == 0 || width < 1 || height < 1)
        {
            InvalidateVisual();
            return;
        }

        var remaining = new Rect(0, 0, width, height);
        totalBytes = tiles.Sum(tile => (double)tile.Size);
        double scale = width * height / totalBytes;
        int first = 0;
        while (first < tiles.Length && remaining.Width > 0 && remaining.Height > 0)
        {
            bool vertical = remaining.Width >= remaining.Height;
            double side = vertical ? remaining.Height : remaining.Width;
            double area = tiles[first].Size * scale;
            double largestArea = area;
            int next = first + 1;
            double ratio = WorstRatio(side, area, largestArea, largestArea);
            while (next < tiles.Length)
            {
                double candidateArea = tiles[next].Size * scale;
                double candidateRatio = WorstRatio(side, area + candidateArea, largestArea, candidateArea);
                if (candidateRatio > ratio)
                    break;
                area += candidateArea;
                ratio = candidateRatio;
                next++;
            }

            double thickness = Math.Min(vertical ? remaining.Width : remaining.Height, area / side);
            double offset = 0;
            for (int i = first; i < next; i++)
            {
                double length = Math.Min(side - offset, tiles[i].Size * scale / thickness);
                if (length <= 0)
                    break;

                var cell = vertical
                    ? new Rect(remaining.X, remaining.Y + offset, thickness, length)
                    : new Rect(remaining.X + offset, remaining.Y, length, thickness);
                if (cell.Width >= 1 && cell.Height >= 1)
                    cells.Add(new(tiles[i], cell));
                offset += length;
            }

            remaining = vertical
                ? new Rect(remaining.X + thickness, remaining.Y, Math.Max(0, remaining.Width - thickness), remaining.Height)
                : new Rect(remaining.X, remaining.Y + thickness, remaining.Width, Math.Max(0, remaining.Height - thickness));
            first = next;
        }
        InvalidateVisual();
    }

    private static double WorstRatio(double side, double area, double largest, double smallest)
    {
        double ratio = side / area;
        return Math.Max(largest * ratio * ratio, 1 / (smallest * ratio * ratio));
    }


    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (cachedMap is null || dpi != cachedDpi)
        {
            cachedMap = BakeTiles(dpi);
            cachedDpi = dpi;
        }
        dc.DrawDrawing(cachedMap);

        foreach (Cell cell in cells)
        {
            bool isSelected = cell.Tile.Item is not null && cell.Tile.Item == selected;
            if (isSelected || cell == hovered)
            {
                Rect frame = Frame(cell.Bounds);
                double radius = Corner(frame);
                dc.DrawRoundedRectangle(null, isSelected ? SelectionPen : HoverPen, frame, radius, radius);
            }
        }
    }

    private DrawingGroup BakeTiles(double dpi)
    {
        var drawing = new DrawingGroup();
        var tileStyles = new Dictionary<(bool Directory, string Key), TileStyle>();
        var taken = new bool[Palette.Length];
        using (DrawingContext dc = drawing.Open())
        {
            foreach (Cell cell in cells)
            {
                Rect frame = Frame(cell.Bounds);
                double radius = Corner(frame);
                TileStyle style = StyleFor(cell.Tile, tileStyles, taken);
                dc.DrawRoundedRectangle(style.Fill, style.Edge, frame, radius, radius);

                if (frame.Width < 42 || frame.Height < 24)
                    continue;

                bool spacious = frame.Width >= 94 && frame.Height >= 85;
                double inset = frame.Width > 113 ? 11 : 6;
                double width = frame.Width - 2 * inset;
                string name = cell.Tile.Name;
                string amount = ByteSize.Format(cell.Tile.Size);
                if (frame.Width >= 150 && frame.Height >= 95 && totalBytes > 0)
                    amount += $"  ·  {(cell.Tile.Size / totalBytes):P0}";

                if (spacious)
                {
                    if (cell.Tile.Item is { } item)
                    {
                        var chip = new Rect(frame.X + inset, frame.Y + inset, 25, 25);
                        dc.DrawRoundedRectangle(IconBackground, null, chip, 7, 7);
                        dc.PushTransform(new TranslateTransform(chip.X + 4.5, chip.Y + 4.5));
                        dc.DrawGeometry(null, IconPen, item.IsDirectory ? FolderIcon : FileIcon);
                        dc.Pop();
                    }

                    DrawText(dc, name, new(frame.X + inset, frame.Bottom - 48), width,
                        LabelFont, LabelBrush, frame.Width >= 150 ? 17 : 14, dpi);
                    DrawText(dc, amount, new(frame.X + inset, frame.Bottom - 24), width, SizeFont, style.Accent, 11, dpi);
                }
                else
                {
                    var position = new Point(frame.X + inset, frame.Y + Math.Min(inset, (frame.Height - 16) / 2));
                    DrawText(dc, name, position, width, LabelFont, LabelBrush, frame.Width > 145 ? 14 : 11, dpi);
                    if (frame.Height >= 43)
                    {
                        position.Offset(0, 18);
                        DrawText(dc, amount, position, width, SizeFont, style.Accent, 11, dpi);
                    }
                }
            }
        }
        drawing.Freeze();
        return drawing;
    }

    private static Rect Frame(Rect bounds)
    {
        double gap = Math.Min(1.6, Math.Min(bounds.Width, bounds.Height) / 4);
        bounds.Inflate(-gap, -gap);
        return bounds;
    }

    private static double Corner(Rect frame) => Math.Min(8, Math.Min(frame.Width, frame.Height) / 3);

    private static void DrawText(DrawingContext dc, string label, Point position, double width, Typeface font,
        Brush brush, int fontSize, double dpi)
    {
        var text = new FormattedText(label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, font, fontSize, brush, dpi)
        {
            MaxTextWidth = width,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis
        };
        dc.DrawText(text, position);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cell? cell = At(e.GetPosition(this));
        if (cell == hovered)
            return;
        hovered = cell;
        Cursor = cell?.Tile.Item is null ? Cursors.Arrow : Cursors.Hand;
        ToolTip = cell is null ? null : $"{cell.Tile.Name}  ·  {ByteSize.Format(cell.Tile.Size)}  ·  {(cell.Tile.Size / totalBytes):P1}";
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        hovered = null;
        ToolTip = null;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (At(e.GetPosition(this))?.Tile.Item is not { } item)
            return;
        ItemClicked?.Invoke(item, e.ClickCount == 2);
        e.Handled = true;
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        if (At(e.GetPosition(this))?.Tile.Item is not { } item)
            return;
        Selected = item;
        ItemMenuRequested?.Invoke(item);
        e.Handled = true;
    }

    private Cell? At(Point point) => cells.Find(cell => cell.Bounds.Contains(point));


    internal static Brush StatisticsAccent(int rank) => Palette[rank % Palette.Length].Accent;

    private static TileStyle StyleFor(Tile tile, Dictionary<(bool Directory, string Key), TileStyle> assigned,
        bool[] taken)
    {
        if (tile.Item is not { } item)
            return Remainder;

        var key = (item.IsDirectory, item.IsDirectory ? item.Name : item.Extension.ToUpperInvariant());
        if (assigned.TryGetValue(key, out TileStyle? style))
            return style;

        int start = PaletteIndex(key.Item2);
        int color = start;
        while (taken[color])
        {
            color = (color + 1) % Palette.Length;
            if (color == start)
                break;
        }

        taken[color] = true;
        style = Palette[color];
        assigned.Add(key, style);
        return style;
    }

    private static Geometry Icon(string path)
    {
        Geometry geometry = Geometry.Parse(path);
        geometry.Freeze();
        return geometry;
    }

    private static int PaletteIndex(ReadOnlySpan<char> category)
    {
        uint hash = 2166136261;
        foreach (char character in category)
            hash = unchecked((hash ^ char.ToUpperInvariant(character)) * 16777619);
        return (int)(hash % Palette.Length);
    }

    private static TileStyle Colors(string top, string bottom, string accent)
    {
        Color topColor = (Color)ColorConverter.ConvertFromString(top);
        Color bottomColor = (Color)ColorConverter.ConvertFromString(bottom);
        Color accentColor = (Color)ColorConverter.ConvertFromString(accent);
        var gradient = new LinearGradientBrush(topColor, bottomColor, new Point(0, 0), new Point(1, 1));
        gradient.Freeze();
        var edgeBrush = new SolidColorBrush(Color.FromArgb(78, accentColor.R, accentColor.G, accentColor.B));
        edgeBrush.Freeze();
        var edge = new Pen(edgeBrush, 1);
        edge.Freeze();
        return new(gradient, edge, ColorBrush(accent));
    }

    private static Brush ColorBrush(string value)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
        brush.Freeze();
        return brush;
    }

    private static Pen Outline(string color, double width)
    {
        var pen = new Pen(ColorBrush(color), width);
        pen.Freeze();
        return pen;
    }
}
