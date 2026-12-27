using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DiskScope;

internal sealed class DiskItem(string name, DiskItem? parent, bool isDirectory, long size = 0)
{
    public string Name { get; } = name;
    public DiskItem? Parent { get; } = parent;
    public bool IsDirectory { get; } = isDirectory;
    public List<DiskItem>? Children { get; private set; }
    public long Size { get; set; } = size;
    public string? ScanIssue { get; set; }
    public bool Scanned { get; set; }
    public bool NeedsRefresh { get; set; }

    public WslLocation? WslRoot { get; init; }
    public WslLocation? LinuxLocation
    {
        get
        {
            DiskItem root = this;
            while (root.Parent is { } parent)
                root = parent;
            return root.WslRoot;
        }
    }

    public string[] RelativeParts()
    {
        var parts = new Stack<string>();
        for (DiskItem part = this; part.Parent is not null; part = part.Parent)
            parts.Push(part.Name);
        return parts.ToArray();
    }

    public string FullPath
    {
        get
        {
            if (Parent is null)
                return Name;
            var parts = new Stack<string>();
            DiskItem root = this;
            while (root.Parent is { } parent)
            {
                parts.Push(root.Name);
                root = parent;
            }
            if (root.WslRoot is not null)
                return root.Name.TrimEnd('/') + "/" + string.Join('/', parts);
            parts.Push(root.Name);
            return Path.Combine(parts.ToArray());
        }
    }
    public string SizeText => ByteSize.Format(Size);
    public string ShareText => Parent?.Size > 0 ? (Size / (double)Parent.Size).ToString("P1") : "—";
    public string Kind => NeedsRefresh ? "Требуется проверка" : IsDirectory ? ScanIssue ?? "Папка" : Extension is "" ? "Файл" : Extension.ToUpperInvariant();
    public string Glyph => IsDirectory ? "\uE8B7" : "\uE7C3";
    public string Extension => Name.LastIndexOf('.') is var dot && dot >= 0 && dot < Name.Length - 1 ? Name[dot..] : string.Empty;

    public void Add(DiskItem child) => (Children ??= []).Add(child);
}

internal static class ByteSize
{
    private static readonly string[] Units = ["Б", "КиБ", "МиБ", "ГиБ", "ТиБ", "ПиБ", "ЭиБ"];

    public static string Format(long bytes)
    {
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value.ToString(unit == 0 ? "N0" : "0.##")} {Units[unit]}";
    }
}

internal sealed record FileGroup(string Name, long Size, long Count)
{
    public string SizeText => ByteSize.Format(Size);
    public string CountText => Count.ToString("N0");
}

internal sealed record ScanProgress(long Bytes, long Files, long Directories, string Path, TimeSpan Elapsed);

internal sealed record ScanResult(
    DiskItem Root, DiskItem[] Largest, FileGroup[] Groups, ScanProgress Progress,
    int SkippedDirectories, int SkippedLinks, bool Cancelled, int SkippedMounts = 0, VolumeSpace? Volume = null);


internal sealed class FileIndex
{
    public const int VisibleLargest = 500;
    public const int LargestLimit = 2048;
    private readonly PriorityQueue<DiskItem, long> largest = new(LargestLimit);
    private readonly Dictionary<string, (long Size, long Count)> extensions = new(StringComparer.OrdinalIgnoreCase);

    public static string GroupName(string extension) => extension.Length == 0 ? "Без расширения" : extension.ToLowerInvariant();

    public void Add(DiskItem file)
    {
        ref var group = ref CollectionsMarshal.GetValueRefOrAddDefault(extensions, file.Extension, out _);
        group.Size += file.Size;
        group.Count++;
        if (largest.Count < LargestLimit)
            largest.Enqueue(file, file.Size);
        else
            largest.EnqueueDequeue(file, file.Size);
    }

    public static (DiskItem[] Largest, FileGroup[] Groups) Summarize(IEnumerable<FileIndex> indexes)
    {
        var top = new PriorityQueue<DiskItem, long>(LargestLimit);
        var allExtensions = new Dictionary<string, (long Size, long Count)>(StringComparer.OrdinalIgnoreCase);
        foreach (FileIndex index in indexes)
        {
            foreach (var item in index.largest.UnorderedItems)
            {
                if (top.Count < LargestLimit)
                    top.Enqueue(item.Element, item.Priority);
                else
                    top.EnqueueDequeue(item.Element, item.Priority);
            }
            foreach (var entry in index.extensions)
            {
                ref var group = ref CollectionsMarshal.GetValueRefOrAddDefault(allExtensions, entry.Key, out _);
                group.Size += entry.Value.Size;
                group.Count += entry.Value.Count;
            }
        }

        var largest = top.UnorderedItems.Select(x => x.Element).OrderByDescending(x => x.Size)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        var groups = allExtensions.Select(x => new FileGroup(GroupName(x.Key),
            x.Value.Size, x.Value.Count)).OrderByDescending(x => x.Size)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        return (largest, groups);
    }
}

internal static partial class DiskScanner
{
    private const uint DirectoryAttribute = 0x10;
    private const uint ReparsePointAttribute = 0x400;
    private const uint ReparseNameSurrogate = 0x20000000;
    private const int FileNotFound = 2;
    private const int NoMoreFiles = 18;
    private const int NotSupported = 50;
    private const int InvalidParameter = 87;
    private const int FindExInfoBasic = 1;
    private const uint LargeFetch = 2;


    private sealed class Worker
    {
        public readonly FileIndex Index = new();
        public long Bytes, Files, Directories;
        public int SkippedDirectories, SkippedLinks, Entries;
    }

    private readonly record struct FolderWork(DiskItem Item, string Path);

    public static ScanResult Scan(string path, IProgress<ScanProgress>? progress, CancellationToken token, int? concurrency = null)
    {
        var clock = Stopwatch.StartNew();
        var root = new DiskItem(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), null, true);
        int workerCount = concurrency ?? WorkerCount(root.Name);
        var workers = Enumerable.Range(0, workerCount).Select(_ => new Worker()).ToArray();
        using var queue = new BlockingCollection<FolderWork>(new ConcurrentStack<FolderWork>());
        int outstanding = 1;
        long lastReport = -140;

        ScanProgress Snapshot(string location)
        {
            long bytes = 0, files = 0, directories = 0;
            foreach (Worker worker in workers)
            {
                bytes += Volatile.Read(ref worker.Bytes);
                files += Volatile.Read(ref worker.Files);
                directories += Volatile.Read(ref worker.Directories);
            }
            return new(bytes, files, directories, location, clock.Elapsed);
        }

        void Report(string nativePath)
        {
            if (progress is null)
                return;
            long previous = Volatile.Read(ref lastReport);
            long now = clock.ElapsedMilliseconds;
            if (now - previous >= 140 && Interlocked.CompareExchange(ref lastReport, now, previous) == previous)
                progress.Report(Snapshot(DisplayPath(nativePath)));
        }

        void Enqueue(FolderWork work)
        {
            Interlocked.Increment(ref outstanding);
            queue.Add(work);
        }

        void FinishFolder()
        {
            if (Interlocked.Decrement(ref outstanding) == 0)
                queue.CompleteAdding();
        }

        if (!token.IsCancellationRequested)
            ReadFolder(new(root, NativePath(root.Name)), workers[0], Enqueue, Report, token);
        FinishFolder();

        void Consume(Worker worker)
        {
            try
            {
                foreach (FolderWork work in queue.GetConsumingEnumerable(token))
                {
                    if (token.IsCancellationRequested)
                        break;
                    ReadFolder(work, worker, Enqueue, Report, token);
                    FinishFolder();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            catch
            {
                queue.CompleteAdding();
                throw;
            }
        }

        if (!queue.IsCompleted && !token.IsCancellationRequested)
        {
            if (workers.Length == 1)
                Consume(workers[0]);
            else
                Parallel.ForEach(workers, new ParallelOptions { MaxDegreeOfParallelism = workerCount }, Consume);
        }

        AggregateSizes(root);
        var (top, groups) = FileIndex.Summarize(workers.Select(worker => worker.Index));
        return new(root, top, groups, Snapshot(root.Name), workers.Sum(x => x.SkippedDirectories),
            workers.Sum(x => x.SkippedLinks), token.IsCancellationRequested);
    }

    private static void ReadFolder(FolderWork folder, Worker worker, Action<FolderWork> enqueue,
        Action<string> report, CancellationToken token)
    {
        DiskItem current = folder.Item;
        current.Scanned = true;
        report(folder.Path);
        if (token.IsCancellationRequested)
        {
            current.ScanIssue = "Не проверена";
            return;
        }

        string pattern = Path.Join(folder.Path, "*");
        using var search = OpenDirectory(pattern, out FindData data, out int error);
        if (search.IsInvalid)
        {
            if (error is not (FileNotFound or NoMoreFiles) ||
                (current.Parent is null && !Directory.Exists(folder.Path)))
                MarkIssue(error);
            return;
        }

        do
        {
            if ((++worker.Entries & 255) == 0)
            {
                if (token.IsCancellationRequested)
                    break;
                report(folder.Path);
            }

            ReadEntry(ref data);
        } while (FindNextFile(search, out data));

        if (token.IsCancellationRequested)
            current.ScanIssue = "Не полностью";
        else if ((error = Marshal.GetLastPInvokeError()) != NoMoreFiles)
            MarkIssue(error);

        void MarkIssue(int nativeError)
        {
            if (current.Parent is null && current.Children is null)
                throw new Win32Exception(nativeError);
            current.ScanIssue = nativeError == 5 ? "Нет доступа" : "Пропущено";
            worker.SkippedDirectories++;
        }

        void ReadEntry(ref FindData entry)
        {
            if (entry.IsDotDirectory)
                return;
            if ((entry.Attributes & ReparsePointAttribute) != 0 &&
                (entry.ReparseTag & ReparseNameSurrogate) != 0)
            {
                worker.SkippedLinks++;
                return;
            }

            string name = entry.GetName();
            if ((entry.Attributes & DirectoryAttribute) != 0)
            {
                var child = new DiskItem(name, current, true);
                current.Add(child);
                worker.Directories++;
                enqueue(new(child, Path.Join(folder.Path, name)));
                return;
            }

            long size = ((long)entry.SizeHigh << 32) | entry.SizeLow;
            var file = new DiskItem(name, current, false, size);
            current.Add(file);
            current.Size += size;
            worker.Bytes += size;
            worker.Files++;
            worker.Index.Add(file);
        }
    }

    private static void AggregateSizes(DiskItem root)
    {
        var folders = new Stack<(DiskItem Folder, bool ChildrenCounted)>();
        folders.Push((root, false));
        while (folders.TryPop(out var entry))
        {
            var folder = entry.Folder;
            if (entry.ChildrenCounted)
            {
                if (folder.Parent is not null)
                    folder.Parent.Size += folder.Size;
            }
            else if (!folder.Scanned)
            {
                folder.ScanIssue = "Не проверена";
            }
            else if (folder.Children is { } children)
            {
                folders.Push((folder, true));
                foreach (DiskItem child in children)
                {
                    if (child.IsDirectory)
                        folders.Push((child, false));
                }
            }
        }
    }

    private static unsafe int WorkerCount(string path)
    {
        const uint ioControlStorageQueryProperty = 0x2d1400;
        const int seekPenaltyProperty = 7;

        string? volume = Path.GetPathRoot(DisplayPath(NativePath(path)));
        if (volume is not { Length: 3 } || new DriveInfo(volume).DriveType != DriveType.Fixed)
            return 1;

        using SafeFileHandle handle = OpenVolume(@"\\.\" + volume[..2], 0, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid)
            return 1;

        // STORAGE_PROPERTY_QUERY with PropertyStandardQuery and no additional parameters.
        int* query = stackalloc int[3] { seekPenaltyProperty, 0, 0 };
        byte* descriptor = stackalloc byte[12];
        bool ok = DeviceIoControl(handle, ioControlStorageQueryProperty, query, 12, descriptor, 12, out uint bytes, IntPtr.Zero);
        return ok && bytes >= 9 && descriptor[8] == 0 ? Math.Clamp(Environment.ProcessorCount / 2, 1, 8) : 1;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle OpenVolume(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool DeviceIoControl(SafeFileHandle device, uint command, void* input, uint inputSize,
        void* output, uint outputSize, out uint bytesReturned, IntPtr overlapped);

    private static FindHandle OpenDirectory(string pattern, out FindData data, out int error)
    {
        FindHandle handle = FindFirstFileEx(pattern, FindExInfoBasic, out data, 0, IntPtr.Zero, LargeFetch);
        error = Marshal.GetLastPInvokeError();
        if (!handle.IsInvalid || error is not (NotSupported or InvalidParameter))
            return handle;
        handle.Dispose();
        handle = FindFirstFileEx(pattern, FindExInfoBasic, out data, 0, IntPtr.Zero, 0);
        error = Marshal.GetLastPInvokeError();
        return handle;
    }

    private static string NativePath(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            return path;
        return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }

    private static string DisplayPath(string path) => path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)
        ? @"\\" + path[8..]
        : path[4..];

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct FindData
    {
        public uint Attributes;
        private fixed uint timestamps[6];
        public uint SizeHigh;
        public uint SizeLow;
        public uint ReparseTag;
        private uint reserved;
        private fixed char name[260];
        private fixed char alternateName[14];

        public bool IsDotDirectory => name[0] == '.' && (name[1] == '\0' || (name[1] == '.' && name[2] == '\0'));

        public string GetName()
        {
            fixed (char* pointer = name)
                return new string(pointer);
        }
    }

    private sealed class FindHandle() : SafeHandleMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => FindClose(handle);
    }

    [LibraryImport("kernel32.dll", EntryPoint = "FindFirstFileExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial FindHandle FindFirstFileEx(string path, int infoLevel, out FindData data,
        int searchOperation, IntPtr filter, uint flags);

    [LibraryImport("kernel32.dll", EntryPoint = "FindNextFileW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindNextFile(FindHandle search, out FindData data);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindClose(IntPtr search);
}
