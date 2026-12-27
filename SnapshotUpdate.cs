using System.Runtime.InteropServices;

namespace DiskScope;

internal static class SnapshotUpdate
{
    internal static bool Includes(DiskItem item, IReadOnlySet<DiskItem> roots)
    {
        for (DiskItem? part = item; part is not null; part = part.Parent)
        {
            if (roots.Contains(part))
                return true;
        }
        return false;
    }

    public static ScanResult Remove(ScanResult snapshot, IReadOnlySet<DiskItem> removed, IReadOnlySet<DiskItem> uncertain)
    {
        lock (snapshot.Root)
        {
            foreach (DiskItem item in uncertain)
                item.NeedsRefresh = true;
            if (removed.Count == 0)
                return snapshot;

            long bytes = 0, files = 0, directories = 0;
            var extensionDeltas = new Dictionary<string, (long Size, long Count)>(StringComparer.OrdinalIgnoreCase);
            var applied = new HashSet<DiskItem>();
            foreach (var siblings in removed.Where(item => item.Parent is not null && !Includes(item.Parent, removed))
                .GroupBy(item => item.Parent!))
            {
                var detached = new List<DiskItem>();
                siblings.Key.Children?.RemoveAll(child =>
                {
                    if (!removed.Contains(child))
                        return false;
                    detached.Add(child);
                    return true;
                });

                foreach (DiskItem item in detached)
                {
                    applied.Add(item);
                    bytes += item.Size;
                    for (DiskItem? parent = item.Parent; parent is not null; parent = parent.Parent)
                        parent.Size -= item.Size;

                    foreach (DiskItem descendant in Walk(item))
                    {
                        if (descendant.IsDirectory)
                        {
                            directories++;
                            continue;
                        }

                        files++;
                        string extension = descendant.Extension;
                        ref var delta = ref CollectionsMarshal.GetValueRefOrAddDefault(extensionDeltas, extension, out _);
                        delta.Size += descendant.Size;
                        delta.Count++;
                    }
                }
            }

            if (applied.Count == 0)
                return snapshot;

            var groups = snapshot.Groups.ToDictionary(group => group.Name, StringComparer.OrdinalIgnoreCase);
            foreach (var entry in extensionDeltas)
            {
                string name = FileIndex.GroupName(entry.Key);
                FileGroup group = groups[name];
                if (group.Count == entry.Value.Count)
                    groups.Remove(name);
                else
                    groups[name] = group with { Size = group.Size - entry.Value.Size, Count = group.Count - entry.Value.Count };
            }

            // Keep a reserve beyond the visible top. Refill from the in-memory tree only if needed.
            long remainingFiles = snapshot.Progress.Files - files;
            DiskItem[] largest = snapshot.Largest.Where(item => !Includes(item, applied)).ToArray();
            if (largest.Length < Math.Min(remainingFiles, FileIndex.VisibleLargest))
                largest = RefillLargest(snapshot.Root);

            return snapshot with
            {
                Largest = largest,
                Groups = groups.Values.OrderByDescending(group => group.Size)
                    .ThenBy(group => group.Name, StringComparer.OrdinalIgnoreCase).ToArray(),
                Progress = snapshot.Progress with
                {
                    Bytes = snapshot.Progress.Bytes - bytes,
                    Files = remainingFiles,
                    Directories = snapshot.Progress.Directories - directories
                }
            };
        }
    }

    private static DiskItem[] RefillLargest(DiskItem root)
    {
        var largest = new PriorityQueue<DiskItem, long>(FileIndex.LargestLimit);
        var pending = new Stack<DiskItem>();
        pending.Push(root);
        while (pending.TryPop(out DiskItem? item))
        {
            if (largest.Count == FileIndex.LargestLimit && largest.TryPeek(out _, out long minimum) && item.Size <= minimum)
                continue;
            if (item.Children is { } children)
            {
                foreach (DiskItem child in children)
                    pending.Push(child);
            }
            else if (!item.IsDirectory)
            {
                if (largest.Count < FileIndex.LargestLimit)
                    largest.Enqueue(item, item.Size);
                else
                    largest.EnqueueDequeue(item, item.Size);
            }
        }

        return largest.UnorderedItems.Select(pair => pair.Element).OrderByDescending(item => item.Size)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IEnumerable<DiskItem> Walk(DiskItem root)
    {
        var stack = new Stack<DiskItem>();
        stack.Push(root);
        while (stack.TryPop(out DiskItem? item))
        {
            yield return item;
            if (item.Children is { } children)
            {
                foreach (DiskItem child in children)
                    stack.Push(child);
            }
        }
    }
}
