using System.IO;
using Microsoft.VisualBasic.FileIO;

namespace DiskScope;

internal static class WindowsFileActions
{
    public static bool CanRecycle(DiskItem item)
    {
        if (item.LinuxLocation is not null)
            return true;
        return HasRecycleBin(item.FullPath);
    }

    public static bool HasRecycleBin(string path)
    {
        string? volume = Path.GetPathRoot(path);
        return volume is { Length: 3 } && new DriveInfo(volume).DriveType == DriveType.Fixed;
    }

    public static bool IsMissing(DiskItem item)
    {
        try
        {
            _ = File.GetAttributes(item.FullPath);
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void Remove(DiskItem item, bool permanently)
    {
        string path = item.FullPath;
        for (DirectoryInfo? ancestor = Directory.GetParent(path); ancestor is not null; ancestor = ancestor.Parent)
        {
            if (ancestor.LinkTarget is not null)
                throw new IOException("Путь к элементу проходит через ссылку или точку монтирования.");
        }

        FileAttributes attributes = File.GetAttributes(path);
        if (attributes.HasFlag(FileAttributes.Directory) != item.IsDirectory ||
            (item.IsDirectory ? new DirectoryInfo(path).LinkTarget : new FileInfo(path).LinkTarget) is not null)
            throw new IOException("Элемент изменился после сканирования.");

        if (item.IsDirectory)
            VerifyDirectory(path);

        if (permanently)
        {
            if (item.IsDirectory)
                Directory.Delete(path, recursive: true);
            else
                File.Delete(path);
        }
        else
        {
            if (!CanRecycle(item))
                throw new IOException("Для этого диска недоступна корзина Windows.");
            if (item.IsDirectory)
                FileSystem.DeleteDirectory(path, UIOption.AllDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
            else
                FileSystem.DeleteFile(path, UIOption.AllDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
        }
    }

    private static void VerifyDirectory(string path)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(path));
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        while (pending.TryPop(out DirectoryInfo? folder))
        {
            foreach (DirectoryInfo child in folder.EnumerateDirectories("*", options))
            {
                if (child.Attributes.HasFlag(FileAttributes.ReparsePoint) && child.LinkTarget is not null)
                    throw new IOException("Папка содержит ссылку или точку монтирования.");
                pending.Push(child);
            }
        }
    }
}
