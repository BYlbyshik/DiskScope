using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DiskScope;

public partial class MainWindow : Window
{
    private sealed record DriveChoice(string Path, string Label);
    private enum View { Contents, Largest, Types }

    private readonly DispatcherTimer filterTimer;
    private readonly DispatcherTimer scanTimer;
    private readonly Stopwatch scanClock = new();
    private CancellationTokenSource? scanCancellation;
    private ScanResult? result;
    private DiskItem? current;
    private string? targetPath;
    private int rowsRevision;
    private int mapRevision;
    private int volumeRevision;
    private bool ready;
    private bool closing;
    private bool sortByName;
    private bool sortAscending;
    private int visibleRows;
    private RowOrder? rowOrder;
    private sealed record RowOrder(ScanResult Snapshot, DiskItem Folder, View View, bool ByName, bool Ascending, Array Items);

    public MainWindow()
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ru-RU");
        InitializeComponent();
        filterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        filterTimer.Tick += async (_, _) =>
        {
            filterTimer.Stop();
            await RefreshRows();
        };
        scanTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        scanTimer.Tick += (_, _) => Elapsed.Text = FormatTime(scanClock.Elapsed);
        Map.ItemClicked += MapClicked;
        AttachFileMenus();
        AttachAdvancedView();
        ready = true;
        UpdateCleanupSelection();
        ScanButton.IsEnabled = false;
    }

    private View ActiveView => FilesTab.IsChecked == true ? View.Largest :
        TypesTab.IsChecked == true ? View.Types : View.Contents;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        int enabled = 1;
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (DwmSetWindowAttribute(handle, 20, ref enabled, sizeof(int)) != 0)
            DwmSetWindowAttribute(handle, 19, ref enabled, sizeof(int));
    }

    private async void WindowLoaded(object sender, RoutedEventArgs e)
    {
        var drives = await Task.Run(() =>
        {
            try
            {
                return DriveInfo.GetDrives().Select(drive => new DriveChoice(drive.Name, drive.DriveType switch
                {
                    DriveType.Fixed => drive.Name + "  Локальный",
                    DriveType.Removable => drive.Name + "  Съёмный",
                    DriveType.Network => drive.Name + "  Сетевой",
                    _ => drive.Name
                })).ToArray();
            }
            catch (IOException)
            {
                return Array.Empty<DriveChoice>();
            }
        });
        if (closing)
            return;

        _ = AddWslChoices(drives);
        Drives.ItemsSource = drives;
        string? systemDrive = Path.GetPathRoot(Environment.SystemDirectory);
        Drives.SelectedItem = drives.FirstOrDefault(drive => StringComparer.OrdinalIgnoreCase.Equals(drive.Path, systemDrive))
            ?? drives.FirstOrDefault();
        if (Environment.GetCommandLineArgs().Skip(1).FirstOrDefault() is { } path)
        {
            try
            {
                string fullPath = Path.GetFullPath(path);
                if (Drives.SelectedItem is DriveChoice drive && !drive.Path.Equals(fullPath, StringComparison.OrdinalIgnoreCase))
                    Drives.SelectedIndex = -1;
                SetTarget(fullPath);
                await Scan();
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
            {
                Status.Text = $"Недопустимый путь · {ex.Message}";
                StatusDot.Fill = Brushes.Salmon;
            }
        }
    }

    private async Task AddWslChoices(DriveChoice[] drives)
    {
        string[] distributions = await WslScanner.GetDistributions();
        if (closing || distributions.Length == 0)
            return;
        var selected = Drives.SelectedItem;
        Drives.ItemsSource = drives.Concat(distributions.Select(name =>
            new DriveChoice(new WslLocation(name, "/").UncPath, $"WSL · {name}"))).ToArray();
        Drives.SelectedItem = selected;
    }

    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        closing = true;
        filterTimer.Stop();
        scanTimer.Stop();
        scanCancellation?.Cancel();
        cleanupSearch?.Cancel();
    }

    private void DriveChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ready && Drives.SelectedItem is DriveChoice drive)
            SetTarget(drive.Path);
    }

    private async void PickFolder(object sender, RoutedEventArgs e)
    {
        if (scanCancellation is not null)
            return;

        var picker = new OpenFolderDialog { Title = "Выберите папку для сканирования" };
        if (targetPath is not null)
            picker.InitialDirectory = targetPath;
        if (picker.ShowDialog(this) != true)
            return;

        Drives.SelectedIndex = -1;
        SetTarget(picker.FolderName);
        await Scan();
    }

    private void SetTarget(string path)
    {
        if (string.Equals(targetPath, path, StringComparison.Ordinal))
            return;
        targetPath = path;
        string source = WslLocation.Parse(path)?.DisplayPath ?? path;
        string folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        ScopeLabel.Text = Drives.SelectedItem is DriveChoice drive && string.Equals(drive.Path, path, StringComparison.OrdinalIgnoreCase)
            ? "" : folderName.Length == 0 ? source : folderName;
        ScopeLabel.ToolTip = source;
        ClearResults();
        ShowPath(path);
        Status.Text = "Готов к сканированию";
        MapEmptyTitle.Text = "Всё готово к сканированию";
        MapEmptyDetail.Text = "Нажмите «Сканировать», чтобы увидеть крупные файлы и папки.";
        ScanButton.IsEnabled = true;
        _ = RefreshVolume(path);
    }

    private void ShowPath(string path)
    {
        PathLabel.Text = path.Length > 51 ? $"{path[..14]}…{path[^35..]}" : path;
        PathLabel.ToolTip = path;
    }

    private async Task RefreshVolume(string path, bool keepDisplayed = false)
    {
        int revision = ++volumeRevision;
        if (!keepDisplayed)
        {
            VolumeFree.Text = "—";
            VolumeUsage.Value = 0;
            VolumeUsage.ToolTip = "Доля занятого места на диске";
        }


        if (WslLocation.Parse(path) is { } location)
        {
            VolumeTitle.Text = $"Свободно · {location.Distribution}";
            if (result?.Volume is { } linux)
                ShowVolume(linux);
            return;
        }

        string? root = Path.GetPathRoot(path);
        VolumeTitle.Text = string.IsNullOrEmpty(root) || root.Length > 3
            ? "Свободно на диске" : $"Свободно на {root[..2]}";
        if (string.IsNullOrEmpty(root) || root.Length > 3)
            return;

        var volume = await Task.Run<(long Free, long Available, long Total)?>(() =>
        {
            try
            {
                var drive = new DriveInfo(root);
                return (drive.TotalFreeSpace, drive.AvailableFreeSpace, drive.TotalSize);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        });

        if (closing || revision != volumeRevision || volume is not { Total: > 0 } disk)
            return;
        ShowVolume(new(disk.Free, disk.Available, disk.Total));
    }

    private void ShowVolume(VolumeSpace disk)
    {
        if (disk.Total <= 0)
            return;
        VolumeFree.Text = ByteSize.Format(disk.Available);
        VolumeUsage.Value = Math.Clamp(1 - disk.Free / (double)disk.Total, 0, 1);
        VolumeUsage.ToolTip = $"Занято {ByteSize.Format(disk.Total - disk.Free)} из {ByteSize.Format(disk.Total)}";
    }

    private async void ScanClicked(object sender, RoutedEventArgs e)
    {
        if (scanCancellation is not null)
            StopScan();
        else
            await Scan();
    }

    private void StopScan()
    {
        Status.Text = "Остановка сканирования…";
        ScanButton.IsEnabled = false;
        scanCancellation?.Cancel();
        cleanupSearch?.Cancel();
    }

    private async Task Scan()
    {
        if (fileActionInProgress || scanCancellation is not null || targetPath is not { } target)
            return;

        WslLocation? linux = WslLocation.Parse(target);
        string label = linux?.DisplayPath ?? target;

        using var cancellation = new CancellationTokenSource();
        scanCancellation = cancellation;
        ClearResults();
        ShowPath(label);
        Drives.IsEnabled = FolderButton.IsEnabled = false;
        ScanButton.Content = "Остановить";
        ScanButton.ToolTip = "Остановить сканирование (Esc)";
        Status.Text = $"Сканирование · {label}";
        MapEmptyTitle.Text = "Идёт сканирование";
        MapEmptyDetail.Text = "Карту можно открыть после завершения или остановки.";
        EmptyRows.Text = "Обход файлов и папок…";
        var progress = new Progress<ScanProgress>(snapshot =>
        {
            if (closing || scanCancellation != cancellation || cancellation.IsCancellationRequested)
                return;
            ShowMetrics(snapshot);
            Status.Text = $"Сканирование · {snapshot.Path}";
        });
        scanClock.Restart();
        scanTimer.Start();

        try
        {
            if (linux is null && WslLocation.IsWslShare(target))
                throw new IOException("Выберите конкретный дистрибутив WSL.");
            ScanResult completed = linux is null
                ? await Task.Run(() => DiskScanner.Scan(target, progress, cancellation.Token))
                : await WslScanner.Scan(linux, progress, cancellation.Token);
            if (closing)
                return;
            scanTimer.Stop();
            result = completed;
            ShowMetrics(completed.Progress);
            Elapsed.Text = FormatTime(completed.Progress.Elapsed);
            string skips = completed.SkippedDirectories > 0 ? $"  ·  Пропущено: {completed.SkippedDirectories:N0}" : "";
            string links = completed.SkippedLinks > 0 ? $"  ·  Ссылок: {completed.SkippedLinks:N0}" : "";
            string mounts = completed.SkippedMounts > 0 ? $"  ·  Точки монтирования: {completed.SkippedMounts:N0}" : "";
            Status.Text = (completed.Cancelled ? "Остановлено · Показаны частичные результаты" : "Сканирование завершено") + skips + links + mounts;
            StatusDot.Fill = completed.Cancelled || completed.SkippedDirectories > 0 ? Brushes.Goldenrod : (Brush)FindResource("Accent");
            await Navigate(completed.Root);
            await RefreshAdvanced();
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            if (closing)
                return;
            Status.Text = $"Не удалось открыть «{target}» · {ex.Message}";
            StatusDot.Fill = Brushes.Salmon;
            MapEmptyTitle.Text = "Не удалось отсканировать";
            MapEmptyDetail.Text = "Проверьте доступ к диску или выберите другую папку.";
            EmptyRows.Text = "Нет результатов";
        }
        finally
        {
            scanTimer.Stop();
            scanClock.Stop();
            scanCancellation = null;
            if (!closing)
            {
                Drives.IsEnabled = FolderButton.IsEnabled = ScanButton.IsEnabled = true;
                ScanButton.Content = "Сканировать";
                ScanButton.ToolTip = "Начать сканирование (F5)";
                UpdateCleanupSelection();
                _ = RefreshVolume(target, keepDisplayed: true);
            }
        }
    }

    private void ShowMetrics(ScanProgress snapshot)
    {
        MetricBytes.Text = ByteSize.Format(snapshot.Bytes);
        MetricFiles.Text = snapshot.Files.ToString("N0");
        MetricDirectories.Text = snapshot.Directories.ToString("N0");
    }

    private static string FormatTime(TimeSpan elapsed) => elapsed.TotalMinutes < 1
        ? $"{elapsed.TotalSeconds:0.00} с" : $"{elapsed:h\\:mm\\:ss}";

    private void ClearResults()
    {
        rowsRevision++;
        mapRevision++;
        filterTimer.Stop();
        result = null;
        ClearAdvanced();
        mapMenuItem = null;
        current = null;
        rowOrder = null;
        Results.ItemsSource = null;
        SelectionInfo.Text = "";
        MetricBytes.Text = MetricFiles.Text = MetricDirectories.Text = "—";
        StatusDot.Fill = (Brush)FindResource("Accent");
        Elapsed.Text = "";
        ShowPath(targetPath ?? "Папка не выбрана");
        EmptyRows.Text = "Результаты появятся после сканирования";
        EmptyRows.Visibility = Visibility.Visible;
        MapEmpty.Visibility = Visibility.Visible;
        MapTotal.Text = "";
        Map.SetData([]);
        UpButton.IsEnabled = RootButton.IsEnabled = false;
    }

    private async Task Navigate(DiskItem folder)
    {
        current = folder;
        if (ActiveView != View.Contents)
            ContentsTab.IsChecked = true;
        FilterBox.Clear();
        filterTimer.Stop();
        ShowPath(folder.FullPath);
        await Task.WhenAll(RefreshRows(), RefreshMap(folder, result?.Root ?? folder));
    }

    private async Task RefreshMap(DiskItem folder, DiskItem root, bool keepPrevious = false)
    {
        int revision = ++mapRevision;
        UpButton.IsEnabled = RootButton.IsEnabled = folder.Parent is not null;
        MapTotal.Text = folder.SizeText;
        Map.Selected = null;
        if (!keepPrevious)
        {
            Map.SetData([]);
            MapEmpty.Visibility = Visibility.Collapsed;
        }

        TreemapView.Tile[] tiles = await Task.Run(() =>
        {
            lock (root)
                return TreemapView.CreateData(folder);
        });
        if (closing || revision != mapRevision)
            return;

        Map.SetData(tiles);
        MapEmpty.Visibility = tiles.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        MapEmptyTitle.Text = folder.ScanIssue ?? "Нет данных для карты";
        MapEmptyDetail.Text = folder.ScanIssue is null ? "В этой папке нет элементов с ненулевым размером." : "";
    }


    private async Task RefreshRows(DiskItem? select = null)
    {
        if (!ready || closing || result is not { } completed || current is not { } folder)
            return;
        int revision = ++rowsRevision;
        View view = ActiveView;
        string filter = FilterBox.Text.Trim();
        bool byName = sortByName, ascending = sortAscending;
        ShowPath(view == View.Contents ? folder.FullPath : completed.Root.FullPath);
        ShareTitle.Text = view == View.Types ? "Файлов" : "Доля папки";
        Results.ItemTemplate = (DataTemplate)FindResource(view == View.Types ? "TypeRow" : "DiskRow");
        NameSort.Content = byName ? $"Имя {(ascending ? "↑" : "↓")}" : "Имя";
        SizeSort.Content = byName ? "Размер" : $"Размер {(ascending ? "↑" : "↓")}";

        RowOrder? cached = rowOrder;
        var (ordered, items) = await Task.Run(() =>
        {
            lock (completed.Root)
            {
                if (view == View.Types)
                {
                    var all = Matches(cached) && cached!.Items is FileGroup[] sorted ? sorted :
                        SortItems(completed.Groups, item => item.Name, item => item.Size, byName, ascending);
                    return ((Array)all, (Array)FilterItems(all, item => item.Name, filter));
                }

                IReadOnlyList<DiskItem> entries = view == View.Largest
                    ? new ArraySegment<DiskItem>(completed.Largest, 0, Math.Min(completed.Largest.Length, FileIndex.VisibleLargest))
                    : folder.Children as IReadOnlyList<DiskItem> ?? Array.Empty<DiskItem>();
                var disks = Matches(cached) && cached!.Items is DiskItem[] sortedDisks ? sortedDisks :
                    SortItems(entries, item => item.Name, item => item.Size, byName, ascending);
                return ((Array)disks, (Array)FilterItems(disks, item => item.Name, filter));
            }
        });

        if (closing || revision != rowsRevision)
            return;

        rowOrder = new(completed, folder, view, byName, ascending, ordered);

        bool Matches(RowOrder? order) => order is not null && ReferenceEquals(order.Snapshot, completed) &&
            order.Folder == folder && order.View == view && order.ByName == byName && order.Ascending == ascending;
        visibleRows = items.Length;
        Results.ItemsSource = items;
        if (select is not null && Results.Items.Contains(select))
        {
            Results.SelectedItem = select;
            Results.ScrollIntoView(select);
        }
        else
        {
            ShowSelection();
            if (items.Length > 0)
                Results.ScrollIntoView(items.GetValue(0));
        }

        EmptyRows.Text = filter.Length > 0 ? "Совпадений нет" : folder.ScanIssue ?? "Здесь пока пусто";
        EmptyRows.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static T[] SortItems<T>(IReadOnlyList<T> entries, Func<T, string> name, Func<T, long> size,
        bool byName, bool ascending)
    {
        var names = StringComparer.OrdinalIgnoreCase;
        if (byName)
            return (ascending ? entries.OrderBy(name, names) : entries.OrderByDescending(name, names)).ToArray();
        return (ascending ? entries.OrderBy(size) : entries.OrderByDescending(size)).ThenBy(name, names).ToArray();
    }

    private static T[] FilterItems<T>(T[] ordered, Func<T, string> name, string filter) =>
        filter.Length == 0 ? ordered : ordered.Where(item => name(item).Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();

    private async void TabChanged(object sender, RoutedEventArgs e)
    {
        if (ready)
            await RefreshRows();
    }

    private void FilterChanged(object sender, TextChangedEventArgs e)
    {
        if (!ready)
            return;
        FilterHint.Visibility = FilterBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        filterTimer.Stop();
        filterTimer.Start();
    }

    private async void SortByName(object sender, RoutedEventArgs e)
    {
        sortAscending = !sortByName || !sortAscending;
        sortByName = true;
        await RefreshRows();
    }

    private async void SortBySize(object sender, RoutedEventArgs e)
    {
        sortAscending = !sortByName && !sortAscending;
        sortByName = false;
        await RefreshRows();
    }

    private async void GoUp(object sender, RoutedEventArgs e)
    {
        if (current?.Parent is { } parent)
            await Navigate(parent);
    }

    private async void GoRoot(object sender, RoutedEventArgs e)
    {
        if (result?.Root is { } root)
            await Navigate(root);
    }

    private async void MapClicked(DiskItem item, bool activate)
    {
        if (activate)
        {
            await Activate(item);
            return;
        }
        if (ActiveView == View.Contents && Results.Items.Contains(item))
        {
            Results.SelectedItem = item;
            Results.ScrollIntoView(item);
            return;
        }
        ContentsTab.IsChecked = true;
        FilterBox.Clear();
        filterTimer.Stop();
        await RefreshRows(item);
    }

    private void ResultSelected(object sender, SelectionChangedEventArgs e) => ShowSelection();

    private void ShowSelection()
    {
        if (!ready)
            return;

        DiskItem? item = Results.SelectedItem as DiskItem;
        Map.Selected = item?.Parent == current ? item : null;
        SelectionInfo.Text = item?.FullPath ?? (Results.SelectedItem as FileGroup)?.Name ??
            (result is null ? "" : $"{visibleRows:N0} элементов" + (ActiveView == View.Largest ? " · до 500 файлов во всём скане" : ""));
    }

    private async void ResultActivated(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(Results, source) is ListBoxItem { DataContext: DiskItem item })
            await Activate(item);
    }

    private async Task Activate(DiskItem item)
    {
        if (item.IsDirectory)
            await Navigate(item);
        else
            Reveal(item);
    }

    private void SelectContextRow(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(Results, source) is ListBoxItem row)
            row.IsSelected = true;
        else
            Results.SelectedIndex = -1;
    }

    private void Reveal(DiskItem item)
    {
        string? path = ExplorerPath(item);
        if (path is null)
        {
            Status.Text = "Имя Linux содержит символы, которые Проводник не поддерживает.";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = false })?.Dispose();
        }
        catch (Win32Exception ex)
        {
            Status.Text = $"Не удалось открыть Проводник · {ex.Message}";
        }
    }

    private void CopyPath(DiskItem item)
    {
        try
        {
            Clipboard.SetText(item.FullPath);
            Status.Text = "Путь скопирован";
        }
        catch (ExternalException)
        {
            Status.Text = "Буфер обмена занят";
        }
    }

    private async void WindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5 && scanCancellation is null)
            await Scan();
        else if (e.Key == Key.Escape && scanCancellation is not null)
            StopScan();
        else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && !advancedMode)
        {
            FilterBox.Focus();
            FilterBox.SelectAll();
        }
        else if ((e.Key == Key.System ? e.SystemKey : e.Key) == Key.Up &&
                 Keyboard.Modifiers == ModifierKeys.Alt && current?.Parent is { } parent)
            await Navigate(parent);
        else if (e.Key == Key.Enter && Results.IsKeyboardFocusWithin && Results.SelectedItem is DiskItem item)
            await Activate(item);
        else
            return;
        e.Handled = true;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
