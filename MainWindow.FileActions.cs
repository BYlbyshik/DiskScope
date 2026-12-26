using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace DiskScope;

public partial class MainWindow
{
    private bool fileActionInProgress;
    private string[]? refreshFolder;
    private string? refreshMessage;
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
        var menu = new ContextMenu();
        var go = new MenuItem();
        var reveal = new MenuItem { Header = "Показать в Проводнике" };
        var copy = new MenuItem { Header = "Копировать путь" };
        var trash = new MenuItem { Header = "В корзину…" };
        var delete = new MenuItem { Header = "Удалить навсегда…" };
        foreach (object item in new object[] { go, reveal, copy, new Separator(), trash, delete })
            menu.Items.Add(item);

        menu.Opened += (_, _) =>
        {
            DiskItem? item = resolve();
            go.Header = item?.IsDirectory == false ? "Перейти в родительскую папку" : "Перейти в папку";
            go.IsEnabled = copy.IsEnabled = item is not null;
            reveal.IsEnabled = item is not null && ExplorerPath(item) is not null;
            delete.IsEnabled = CanRemove(item);
            trash.IsEnabled = delete.IsEnabled && WindowsFileActions.CanRecycle(item!);
        };
        go.Click += async (_, _) =>
        {
            if (resolve() is not { } item)
                return;
            if (item.IsDirectory)
                await Navigate(item);
            else if (item.Parent is { } parent)
            {
                await Navigate(parent);
                if (current == parent)
                    await RefreshRows(item);
            }
        };
        reveal.Click += (_, _) =>
        {
            if (resolve() is { } item)
                Reveal(item);
        };
        copy.Click += (_, _) =>
        {
            if (resolve() is { } item)
                CopyPath(item);
        };
        trash.Click += async (_, _) =>
        {
            if (resolve() is { } item)
                await RemoveItem(item, permanently: false);
        };
        delete.Click += async (_, _) =>
        {
            if (resolve() is { } item)
                await RemoveItem(item, permanently: true);
        };
        return menu;
    }

    private bool CanRemove(DiskItem? item) =>
        item is { Parent: not null, ScanIssue: null } && scanCancellation is null && !fileActionInProgress;

    private async Task RemoveItem(DiskItem item, bool permanently)
    {
        if (!CanRemove(item) || (!permanently && !WindowsFileActions.CanRecycle(item)))
            return;

        string path = item.FullPath;
        string title = permanently ? "Удалить навсегда" : "Переместить в корзину";
        string detail = permanently ? "Восстановить через корзину не получится." :
            item.LinuxLocation is not null ? "Элемент попадёт в корзину Linux." : "Элемент попадёт в корзину Windows.";
        if (MessageBox.Show(this, $"{title}?\n\n{path}\n{item.SizeText}\n\n{detail}", title,
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;

        fileActionInProgress = true;
        Drives.IsEnabled = FolderButton.IsEnabled = ScanButton.IsEnabled = false;
        Status.Text = $"{title} · {path}";
        string status;
        try
        {
            if (item.LinuxLocation is { } linux)
                await WslScanner.Remove(linux, path[(linux.Distribution.Length + 1)..], permanently, item.IsDirectory);
            else
                await Task.Run(() => WindowsFileActions.Remove(item, permanently));
            status = permanently ? "Удалено навсегда" : "Перемещено в корзину";
        }
        catch (OperationCanceledException)
        {
            status = "Удаление отменено";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or NotSupportedException)
        {
            status = "Не удалось удалить";
            if (!closing)
                MessageBox.Show(this, $"{path}\n\n{ex.Message}", status, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            fileActionInProgress = false;
        }
        if (closing)
            return;

        refreshFolder = current?.RelativeParts();
        refreshMessage = status;
        await Scan();
    }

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
