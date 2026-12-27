using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace DiskScope;

internal sealed record WslLocation(string Distribution, string LinuxPath)
{
    public string DisplayPath => $"{Distribution}:{LinuxPath}";
    public string UncPath => $@"\\wsl.localhost\{Distribution}" + LinuxPath.Replace('/', '\\');

    public static bool IsWslShare(string path) => SharePart(path) is not null;

    public static WslLocation? Parse(string path)
    {
        if (SharePart(path) is not { } share)
            return null;
        string[] pieces = share.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (pieces.Length == 0 || pieces.Any(piece => piece is "." or ".."))
            return null;
        return new(pieces[0], "/" + string.Join('/', pieces.Skip(1)));
    }

    private static string? SharePart(string path)
    {
        path = path.Replace('/', '\\');
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            path = @"\\" + path[8..];
        foreach (string prefix in new[] { @"\\wsl$\", @"\\wsl.localhost\" })
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return path[prefix.Length..];
        }
        return null;
    }
}

internal sealed record VolumeSpace(long Free, long Available, long Total);

internal static class WslScanner
{
    private static readonly string WslExecutable = Path.Combine(Environment.SystemDirectory, "wsl.exe");
    private static readonly Lazy<string> WorkerCode = new(() =>
    {
        using var stream = typeof(WslScanner).Assembly.GetManifestResourceStream("DiskScope.WslWorker.py")
            ?? throw new InvalidOperationException("В сборке отсутствует сканер WSL.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    public static async Task<string[]> GetDistributions()
    {
        try
        {
            using var process = Start(["--list", "--quiet"]);
            using var output = new MemoryStream();
            Task stdout = process.StandardOutput.BaseStream.CopyToAsync(output);
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync()).ConfigureAwait(false);
            if (process.ExitCode != 0)
                return [];

            byte[] data = output.ToArray();
            Encoding encoding = data.Contains((byte)0) ? Encoding.Unicode : Encoding.UTF8;
            return encoding.GetString(data).Trim('\uFEFF')
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(name => name.Length > 0 && !name.Any(char.IsControl))
                .ToArray();
        }
        catch (Win32Exception)
        {
            return [];
        }
    }

    public static async Task<ScanResult> Scan(WslLocation location, IProgress<ScanProgress>? progress, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        var index = new FileIndex();
        var root = new DiskItem(location.DisplayPath, null, true) { WslRoot = location };
        DiskItem current = root;
        VolumeSpace? volume = null;
        long bytes = 0, files = 0, directories = 0, lastReport = -140;
        int skipped = 0, links = 0, mounts = 0, entries = 0;

        ScanProgress Snapshot(string path) => new(bytes, files, directories, path, clock.Elapsed);

        void Report()
        {
            long now = clock.ElapsedMilliseconds;
            if (progress is null || now - lastReport < 140)
                return;
            lastReport = now;
            progress.Report(Snapshot(current.FullPath));
        }

        Report();
        await Run(location, ["scan", location.LinuxPath], message =>
        {
            switch (message[0].GetString())
            {
                case "v":
                    volume = new(message[1].GetInt64(), message[2].GetInt64(), message[3].GetInt64());
                    break;
                case "d":
                    var folder = new DiskItem(message[1].GetString()!, current, true);
                    current.Add(folder);
                    current = folder;
                    directories++;
                    break;
                case "u":
                    DiskItem parent = current.Parent ?? throw new IOException("Некорректное дерево WSL.");
                    parent.Size += current.Size;
                    current = parent;
                    break;
                case "f":
                    long size = message[2].GetInt64();
                    var file = new DiskItem(message[1].GetString()!, current, false, size);
                    current.Add(file);
                    current.Size += size;
                    bytes += size;
                    files++;
                    index.Add(file);
                    break;
                case "e":
                    skipped++;
                    break;
                case "l":
                    links++;
                    break;
                case "m":
                    mounts++;
                    break;
            }
            if ((++entries & 255) == 0)
                Report();
        }, token).ConfigureAwait(false);

        while (current.Parent is { } parent)
        {
            current.ScanIssue = "Не полностью";
            parent.Size += current.Size;
            current = parent;
        }
        var (largest, groups) = FileIndex.Summarize([index]);
        return new(root, largest, groups, Snapshot(root.Name), skipped, links, token.IsCancellationRequested, mounts, volume);
    }


    public static async Task<VolumeSpace?> RemoveBatch(WslLocation root, IReadOnlyList<DiskItem> items,
        bool permanently, Action<int, string?> report)
    {
        VolumeSpace? volume = null;
        string request = JsonSerializer.Serialize(items.Select(item => new
        {
            Path = item.FullPath[(root.Distribution.Length + 1)..],
            IsDirectory = item.IsDirectory
        }));
        await Run(root, ["batch", root.LinuxPath, permanently ? "delete" : "trash"], message =>
        {
            switch (message[0].GetString())
            {
                case "r":
                    report(message[1].GetInt32(), message[2].GetString());
                    break;
                case "v":
                    volume = new(message[1].GetInt64(), message[2].GetInt64(), message[3].GetInt64());
                    break;
            }
        }, CancellationToken.None, request).ConfigureAwait(false);
        return volume;
    }

    private static async Task SendInput(Process process, string request)
    {
        using StreamWriter writer = process.StandardInput;
        try
        {
            await writer.WriteAsync(request).ConfigureAwait(false);
            await writer.FlushAsync().ConfigureAwait(false);
        }
        catch (IOException)
        {
            // The worker's exit code and stderr explain an early failure.
        }
    }

    private static async Task Run(WslLocation location, string[] arguments, Action<JsonElement>? handle, CancellationToken token, string? input = null)
    {
        if (token.IsCancellationRequested)
            return;

        using var process = Start(["--distribution", location.Distribution, "--exec",
            "python3", "-I", "-X", "utf8", "-c", WorkerCode.Value, .. arguments], input is not null);
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        Task stdin = input is null ? Task.CompletedTask : SendInput(process, input);
        using var cancellation = token.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
            }
        });

        bool complete = false;
        string? failure = null;
        try
        {
            while (await process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Length == 0)
                    continue;
                using var record = JsonDocument.Parse(line);
                JsonElement value = record.RootElement;
                switch (value[0].GetString())
                {
                    case "z":
                        complete = true;
                        break;
                    case "x":
                        failure = value[1].GetString();
                        break;
                    default:
                        handle?.Invoke(value);
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException)
        {
            if (!token.IsCancellationRequested)
                failure = "WSL вернул неполные данные сканирования.";
            // Closing the read end makes a worker with invalid output stop writing.
            process.StandardOutput.Dispose();
        }

        await process.WaitForExitAsync().ConfigureAwait(false);
        await stdin.ConfigureAwait(false);
        string error = (await stderr.ConfigureAwait(false)).Replace("\0", "").Trim();
        if (token.IsCancellationRequested)
            return;
        if (process.ExitCode != 0 || !complete || failure is not null)
        {
            if (failure is null && (error.Contains("python3", StringComparison.OrdinalIgnoreCase) || process.ExitCode == 127))
                failure = $"Для «{location.Distribution}» требуется python3.";
            throw new IOException(failure ?? (error.Length > 0 ? error : "Дистрибутив WSL не завершил операцию."));
        }
    }

    private static Process Start(string[] arguments, bool redirectInput = false)
    {
        var start = new ProcessStartInfo(WslExecutable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = redirectInput,
            StandardInputEncoding = redirectInput ? new UTF8Encoding(false) : null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new IOException("Не удалось запустить WSL.");
    }
}
