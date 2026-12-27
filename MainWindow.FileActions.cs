using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace DiskScope;

public partial class MainWindow
{
    private bool fileActionInProgress;
    private DiskItem? mapMenuItem;

    private void AttachFileMenus()
    {
        Results.ContextMenu = CreateFileMenu(() => Results.SelectedItem as DiskItem);
        var mapMenu = CreateFileMenu(() => mapMenuItem);
        mapMenu.Placement = PlacementMode.MousePoint;
        mapMenu.PlacementTarget = Map;
        Map.ItemMenuRequested += item =>
        {
            mapMenuItem = item;
            mapMenu.IsOpen = true;
        };
    }

    private ContextMenu CreateFileMenu(Func<DiskItem?> resolve)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("FileContextMenu") };
        var filename = new TextBlock { FontWeight = FontWeights.SemiBold, MaxWidth = 245, TextTrimming = TextTrimming.CharacterEllipsis };
        var size = new TextBlock { FontSize = 11, Foreground = (Brush)FindResource("Muted") };
        var heading = new StackPanel();
        heading.Children.Add(filename);
        heading.Children.Add(size);
        var caption = new MenuItem { Header = heading, IsEnabled = false, Focusable = false,
            Template = (ControlTemplate)FindResource("FileMenuHeading") };

        MenuItem Command(string text, string glyph)
        {
            return new MenuItem
            {
                Header = text,
                Style = (Style)FindResource("FileMenuItem"),
                Icon = new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 14 }
            };
        }

        var go = Command("Перейти в папку", "\uE8B7");
        var reveal = Command("Показать в Проводнике", "\uE838");
        var copy = Command("Копировать путь", "\uE8C8");
        var trash = Command("В корзину…", "\uE74D");
        var delete = Command("Удалить навсегда…", "\uE711");
        delete.Foreground = (Brush)FindResource("WarningInk");
        var divider = new Separator { Style = (Style)FindResource("FileMenuDivider") };
        foreach (object entry in new object[] { caption, go, reveal, copy, divider, trash, delete })
            menu.Items.Add(entry);

        DiskItem? selected = null;
        menu.Opened += (_, _) =>
        {
            selected = resolve();
            filename.Text = selected?.Name ?? "Элемент не выбран";
            size.Text = selected is null ? "" : $"{selected.Kind}  ·  {selected.SizeText}";
            go.Header = selected?.IsDirectory == false ? "Перейти в родительскую папку" : "Перейти в папку";
            go.IsEnabled = copy.IsEnabled = selected is not null;
            reveal.IsEnabled = selected is not null && ExplorerPath(selected) is not null;
            delete.IsEnabled = CanRemove(selected);
            trash.IsEnabled = delete.IsEnabled && WindowsFileActions.CanRecycle(selected!);
        };
        menu.Closed += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            if (!menu.IsOpen)
                selected = null;
        }, System.Windows.Threading.DispatcherPriority.Background);
        go.Click += async (_, _) =>
        {
            if (selected is not { } item)
                return;
            if (item.IsDirectory)
            {
                SetAdvancedMode(false);
                await Navigate(item);
            }
            else
                await ShowItemInResults(item);
        };
        reveal.Click += (_, _) =>
        {
            if (selected is { } item)
                Reveal(item);
        };
        copy.Click += (_, _) =>
        {
            if (selected is { } item)
                CopyPath(item);
        };
        trash.Click += async (_, _) =>
        {
            if (selected is { } item)
                await RemoveItems([item], permanently: false);
        };
        delete.Click += async (_, _) =>
        {
            if (selected is { } item)
                await RemoveItems([item], permanently: true);
        };
        return menu;
    }

    private async Task ShowItemInResults(DiskItem item)
    {
        if (item.Parent is not { } parent)
            return;
        SetAdvancedMode(false);
        await Navigate(parent);
        if (current == parent)
            await RefreshRows(item);
    }

    private static bool CanRecycleTarget(string target) =>
        WslLocation.Parse(target) is not null || WindowsFileActions.HasRecycleBin(target);

    private bool CanRemove(DiskItem? item)
    {
        if (item is not { Parent: not null, ScanIssue: null } || scanCancellation is not null || fileActionInProgress)
            return false;
        DiskItem root = item;
        while (true)
        {
            if (root.NeedsRefresh)
                return false;
            if (root.Parent is not { } parent)
                return root == result?.Root;
            root = parent;
        }
    }

    private async Task RemoveItems(DiskItem[] requested, bool permanently)
    {
        if (result is not { } snapshot || fileActionInProgress)
            return;
        var eligible = requested.Where(CanRemove).ToHashSet();
        DiskItem[] items = eligible.Where(item => !SnapshotUpdate.Includes(item.Parent!, eligible) &&
            (permanently || WindowsFileActions.CanRecycle(item))).ToArray();
        if (items.Length == 0)
            return;

        string title = permanently ? "Удалить навсегда" : "Переместить в корзину";
        string paths = string.Join("\n", items.Take(5).Select(item => item.FullPath));
        if (items.Length > 5)
            paths += $"\n… и ещё {items.Length - 5:N0}";
        string detail = permanently ? "Восстановить через корзину не получится." :
            snapshot.Root.WslRoot is not null ? "Элементы попадут в корзину Linux." : "Элементы попадут в корзину Windows.";
        if (MessageBox.Show(this, $"{title}?\n\n{paths}\n\n{items.Length:N0} элементов · {ByteSize.Format(items.Sum(item => item.Size))}\n{detail}",
            title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        fileActionInProgress = true;
        Drives.IsEnabled = FolderButton.IsEnabled = ScanButton.IsEnabled = ModeButton.IsEnabled = OverviewButton.IsEnabled = false;
        StandardView.IsEnabled = AdvancedView.IsEnabled = false;
        cleanupSearch?.Cancel();
        cleanupSearch = null;
        Status.Text = $"{title} · {items.Length:N0} элементов";
        var removed = new HashSet<DiskItem>();
        var uncertain = new HashSet<DiskItem>();
        var failures = new List<string>();
        var reports = new HashSet<int>();
        VolumeSpace? volume = null;
        bool cancelled = false;

        void Record(int index, string? error)
        {
            if (index < 0 || index >= items.Length || !reports.Add(index))
                return;
            DiskItem item = items[index];
            if (error is null)
                removed.Add(item);
            else
            {
                if (item.IsDirectory)
                    uncertain.Add(item);
                failures.Add($"{item.FullPath}\n{error}");
            }
        }

        try
        {
            if (snapshot.Root.WslRoot is { } linux)
            {
                try
                {
                    volume = await WslScanner.RemoveBatch(linux, items, permanently, Record);
                }
                catch (Exception ex) when (IsFileOperationError(ex))
                {
                    for (int i = 0; i < items.Length; i++)
                    {
                        if (!reports.Contains(i))
                            Record(i, ex.Message);
                    }
                }
            }
            else
            {
                await Task.Run(() =>
                {
                    for (int i = 0; i < items.Length; i++)
                    {
                        try
                        {
                            WindowsFileActions.Remove(items[i], permanently);
                            Record(i, null);
                        }
                        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                        {
                            // A recursive delete may report a missing child. Only drop the root if it is gone.
                            Record(i, WindowsFileActions.IsMissing(items[i]) ? null : ex.Message);
                        }
                        catch (OperationCanceledException)
                        {
                            cancelled = true;
                            if (items[i].IsDirectory)
                                uncertain.Add(items[i]);
                            break;
                        }
                        catch (Exception ex) when (IsFileOperationError(ex))
                        {
                            Record(i, ex.Message);
                        }
                    }
                });
            }

            if (closing)
                return;
            ScanResult updated = await Task.Run(() => SnapshotUpdate.Remove(snapshot, removed, uncertain));
            if (closing)
                return;
            result = updated with { Volume = volume ?? updated.Volume };
            mapMenuItem = null;
            ShowMetrics(updated.Progress);
            if (targetPath is { } target && (volume is not null || snapshot.Root.WslRoot is null))
                _ = RefreshVolume(target, keepDisplayed: true);
            if (removed.Count > 0 || uncertain.Count > 0)
            {
                while (current?.Parent is { } parent && SnapshotUpdate.Includes(current, removed))
                    current = parent;
                if (current is { } folder)
                    await Task.WhenAll(RefreshRows(), RefreshMap(folder, updated.Root, keepPrevious: true));
                if (cleanupCandidates is { } candidates)
                {
                    cleanupCandidates = candidates.Where(candidate =>
                        !SnapshotUpdate.Includes(candidate.Item, removed) && !SnapshotUpdate.Includes(candidate.Item, uncertain))
                        .OrderByDescending(candidate => candidate.Item.Size).ToArray();
                }
            }
            await RefreshAdvanced();

            string action = permanently ? "Удалено навсегда" : "Перемещено в корзину";
            string completion = removed.Count > 0 ? $"{action}: {removed.Count:N0}" : "Изменений нет";
            if (cancelled)
                completion += " · Операция отменена";
            if (failures.Count > 0)
                completion += $" · Ошибок: {failures.Count:N0}";
            if (uncertain.Count > 0)
                completion += " · Некоторые результаты требуют проверки";
            Status.Text = completion;
            StatusDot.Fill = failures.Count > 0 || uncertain.Count > 0 ? Brushes.Goldenrod : (Brush)FindResource("Accent");
            if (failures.Count > 0)
            {
                string details = string.Join("\n\n", failures.Take(4));
                if (failures.Count > 4)
                    details += $"\n\n… и ещё {failures.Count - 4:N0}";
                MessageBox.Show(this, details, "Некоторые элементы не удалось удалить", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            fileActionInProgress = false;
            if (!closing)
            {
                Drives.IsEnabled = FolderButton.IsEnabled = ScanButton.IsEnabled = ModeButton.IsEnabled = OverviewButton.IsEnabled = true;
                StandardView.IsEnabled = AdvancedView.IsEnabled = true;
                UpdateCleanupSelection();
            }
        }
    }

    private static bool IsFileOperationError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or NotSupportedException;

    private static string? ExplorerPath(DiskItem item)
    {
        if (item.LinuxLocation is not { } linux)
            return item.FullPath;
        string[] parts = item.RelativeParts();
        if (parts.Any(part => part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            return null;
        return parts.Length == 0 ? linux.UncPath :
            linux.UncPath.TrimEnd('\\') + "\\" + string.Join('\\', parts);
    }
}
