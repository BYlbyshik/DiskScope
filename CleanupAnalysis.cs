namespace DiskScope;

internal enum CleanupKind { Temporary, Cache, Build, Logs }

internal sealed record CleanupCandidate(DiskItem Item, CleanupKind Kind)
{
    public string Location
    {
        get
        {
            if (Item.Parent is not { Parent: not null } parent)
                return "В корне сканирования";
            string path = parent.FullPath;
            return path.Length > 43 ? "…" + path[^42..] : path;
        }
    }

    public string Category => Kind switch
    {
        CleanupKind.Temporary => "Временные файлы",
        CleanupKind.Cache => "Кэш",
        CleanupKind.Build => "Сборки и зависимости",
        _ => "Журналы"
    };
}

internal static class CleanupAnalysis
{
    private static readonly HashSet<string> CacheFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cache", "__pycache__", ".pytest_cache", ".ruff_cache", ".mypy_cache", "GPUCache", "Code Cache"
    };

    private static readonly HashSet<string> BuildFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".next", ".nuxt", ".turbo", ".parcel-cache", "TestResults"
    };

    public static CleanupCandidate[] Find(DiskItem root, CancellationToken token)
    {
        lock (root)
        {
            var results = new List<CleanupCandidate>();
            var directories = new Stack<DiskItem>();
            directories.Push(root);
            int inspected = 0;
            while (directories.TryPop(out DiskItem? folder))
            {
                if (folder.Children is not { } children)
                    continue;
                foreach (DiskItem item in children)
                {
                    if ((++inspected & 2047) == 0)
                        token.ThrowIfCancellationRequested();
                    if (item.ScanIssue is not null || item.NeedsRefresh)
                        continue;

                    CleanupKind? kind = Classify(item);
                    if (kind is { } candidate && item.Size > 0)
                        results.Add(new(item, candidate));
                    else if (item.IsDirectory)
                        directories.Push(item);
                }
            }

            token.ThrowIfCancellationRequested();
            return results.OrderByDescending(candidate => candidate.Item.Size).ToArray();
        }
    }

    private static CleanupKind? Classify(DiskItem item)
    {
        if (item.IsDirectory)
        {
            if (CacheFolders.Contains(item.Name))
                return CleanupKind.Cache;
            if (BuildFolders.Contains(item.Name))
                return CleanupKind.Build;
            if (item.Name.Equals("Temp", StringComparison.OrdinalIgnoreCase) &&
                item.Parent is { } parent &&
                (parent.Name.Equals("Windows", StringComparison.OrdinalIgnoreCase) ||
                 parent.Name.Equals("Local", StringComparison.OrdinalIgnoreCase) &&
                 parent.Parent?.Name.Equals("AppData", StringComparison.OrdinalIgnoreCase) == true))
                return CleanupKind.Temporary;
            return null;
        }

        ReadOnlySpan<char> name = item.Name;
        if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith(".temp", StringComparison.OrdinalIgnoreCase))
            return CleanupKind.Temporary;
        if (name.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
            return CleanupKind.Logs;
        return null;
    }
}
