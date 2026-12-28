# DiskScope

DiskScope maps disk usage on Windows. The larger a block on the interactive map, the more space its files and folders take up. You can scan an entire drive, a single directory, or a Linux distribution running under WSL.

**[Download DiskScope for Windows x64](https://github.com/BYlbyshik/DiskScope/releases/latest/download/DiskScope.exe)** · [Scan WSL files](#scan-wsl-files) · [Build from source](#build-from-source)

## Run your first scan

1. Install the [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) if it is missing, then run `DiskScope.exe`.
2. In **Overview** (`Обзор`), select a drive and choose **Scan** (`Сканировать`). To scan one directory, choose **Folder…** (`Папка…`).
3. Double-click a folder on the map or in the list to explore it. Right-click an item to open it in File Explorer or copy its path.

Stop a scan at any time to inspect the results collected so far. **Large files** (`Крупные файлы`) ranks individual files by size. **Types** (`Типы`) groups their sizes by extension.

### What the sizes mean

The map and table report logical file sizes. DiskScope counts each hard link separately and reads the drive's free space from Windows. As a result, the sizes on the map may add up to a different total than the space in use on the drive.

## Scan WSL files

Select **WSL · Ubuntu** or another installed distribution and choose **Scan**. To scan part of the Linux filesystem, browse to a folder such as `\\wsl.localhost\Ubuntu\home`.

The scan runs inside the selected distribution and requires Python 3. DiskScope displays the Linux directory tree, skips symbolic links, and stops at nested mount points. It excludes Windows drives such as `/mnt/c` and network filesystems. To scan a mounted Linux volume, select its directory separately.

## Delete files and folders

Right-click an item in the list or on the map. Choose **Move to Recycle Bin…** (`В корзину…`) or **Delete permanently…** (`Удалить навсегда…`). Review the displayed path before confirming.

DiskScope updates the affected entries, parent folder sizes, map, and statistics without rescanning the entire drive. In WSL, it uses the Linux trash on the same filesystem and stops at mount points during deletion.

## Review cleanup candidates

After a scan, switch from **Overview** (`Обзор`) to **Cleanup** (`Очистка`). This view shows the share of space used by each extension, the average file size, and the number of skipped items.

DiskScope uses folder names and file types to suggest candidates such as temporary files, caches, build outputs, dependencies, and logs. Review each selection before deleting it.

- Filter by category. Hold **Ctrl** or **Shift** to select multiple items.
- Choose **Go to item** (`К элементу`) to inspect the file or folder in Overview.
- When you confirm a deletion, it applies to the entire selection.

## Build from source

Use the .NET 8 SDK or later. Run this command from the repository root.

```powershell
dotnet publish DiskScope.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None
```

---

## 🥔 [Bulba Launcher](https://github.com/BYlbyshik/Bulba-Launcher)

**[Download for Windows](https://github.com/BYlbyshik/Bulba-Launcher/releases/latest/download/Bulba-Launcher.exe) · [Download for Android](https://github.com/BYlbyshik/Bulba-Launcher/releases/latest/download/Bulba-Launcher.apk)**

Browse, install and update BYlbyshik apps from one catalog. Each app also remains available on its own release page.
