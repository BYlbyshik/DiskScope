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

    private const int TileLimit = 96;
    private static readonly Brush[] Palette = [
        ColorBrush("#285B51"), ColorBrush("#304E70"), ColorBrush("#4A426D"), ColorBrush("#37596C"),
        ColorBrush("#62485A"), ColorBrush("#375A42"), ColorBrush("#5F5035"), ColorBrush("#394F79"),
        ColorBrush("#315E66"), ColorBrush("#5C465E"), ColorBrush("#435774"), ColorBrush("#535937")
    ];
    private static readonly Brush RemainderBrush = ColorBrush("#303A45");
    private static readonly Brush LabelBrush = ColorBrush("#F1F7FA");
    private static readonly Brush SizeBrush = ColorBrush("#D3E3E9");
    private static readonly Typeface LabelFont = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface SizeFont = new("Segoe UI");
    private static readonly Pen SelectionPen = Outline("#A2F0D1", 2);
    private static readonly Pen HoverPen = Outline("#EAF3F7", 1);

    private Tile[] tiles = [];
    private readonly List<Cell> cells = [];
    private DiskItem? selected;
    private Cell? hovered;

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
        double scale = width * height / tiles.Sum(tile => (double)tile.Size);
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

        foreach (Cell cell in cells)
        {
            Rect rect = cell.Bounds;
            double padding = Math.Min(1.3, Math.Min(rect.Width, rect.Height) / 4);
            rect.Inflate(-padding, -padding);
            double corner = Math.Min(5, Math.Min(rect.Width, rect.Height) / 3);
            Pen? border = cell.Tile.Item is not null && cell.Tile.Item == selected ? SelectionPen : cell == hovered ? HoverPen : null;
            dc.DrawRoundedRectangle(TileBrush(cell.Tile), border, rect, corner, corner);

            if (rect.Width < 42 || rect.Height < 24)
                continue;

            double inset = rect.Width > 120 ? 10 : 6;
            double textWidth = rect.Width - 2 * inset;
            var textPosition = new Point(rect.X + inset, rect.Y + Math.Min(inset, (rect.Height - 16) / 2));
            DrawText(dc, cell.Tile.Name, textPosition, textWidth, LabelFont, LabelBrush, rect.Width > 145 ? 14 : 11, dpi);
            if (rect.Height >= 46)
            {
                textPosition.Offset(0, 19);
                DrawText(dc, ByteSize.Format(cell.Tile.Size), textPosition, textWidth, SizeFont, SizeBrush, 11, dpi);
            }
        }
    }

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
        ToolTip = cell is null ? null : $"{cell.Tile.Name}  ·  {ByteSize.Format(cell.Tile.Size)}";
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

    private static Brush TileBrush(Tile tile)
    {
        if (tile.Item is not { } item)
            return RemainderBrush;
        ReadOnlySpan<char> category = item.IsDirectory ? item.Name : item.Extension;
        uint hash = 2166136261;
        foreach (char character in category)
            hash = unchecked((hash ^ char.ToUpperInvariant(character)) * 16777619);
        return Palette[hash % Palette.Length];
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
