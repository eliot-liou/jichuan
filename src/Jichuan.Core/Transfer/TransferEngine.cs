using System.Buffers;
using System.Security.Cryptography;
using Jichuan.Core.Common;

namespace Jichuan.Core.Transfer;

public enum ConflictPolicy
{
    Overwrite,
    Skip,
    Rename
}

public enum TransferStatus
{
    Pending,
    Running,
    Paused,
    Completed,
    Error
}

public enum TransferItemStatus
{
    Pending,
    Done,
    Skipped,
    Failed
}

public sealed class TransferItem
{
    public string SourcePath { get; set; } = "";
    public string DestPath { get; set; } = "";
    public long Length { get; set; }
    public long Done { get; set; }
    public TransferItemStatus Status { get; set; } = TransferItemStatus.Pending;
    public string? Error { get; set; }
}

public sealed class TransferJob
{
    public string SourceRoot { get; set; } = "";
    public string DestRoot { get; set; } = "";
    public List<TransferItem> Items { get; set; } = new();
    public long TotalBytes { get; set; }
    public int FileParallelism { get; set; } = 4;
    public int BufferSize { get; set; } = 1024 * 1024;
    public bool Verify { get; set; }
    public ConflictPolicy Policy { get; set; } = ConflictPolicy.Overwrite;
    public bool Move { get; set; }
    public TransferStatus Status { get; set; } = TransferStatus.Pending;
    public string? Error { get; set; }

    public long Done
    {
        get
        {
            long sum = 0;
            foreach (var i in Items) sum += Math.Min(i.Done, i.Length);
            return sum;
        }
    }

    public int FilesDone => Items.Count(i => i.Status is TransferItemStatus.Done or TransferItemStatus.Skipped);
}

public sealed class TransferProgress
{
    public long Done { get; init; }
    public long Total { get; init; }
    public double SpeedBps { get; init; }
    public int FilesDone { get; init; }
    public int FilesTotal { get; init; }
    public TransferStatus Status { get; init; }

    public double Percent => Total > 0 ? Math.Min(100.0, Done * 100.0 / Total) : 0;
}

/// <summary>枚举源目录，生成目标映射与总量。</summary>
public static class TransferJobFactory
{
    public static TransferJob CreateFromDirectory(string sourceRoot, string destRoot,
        ConflictPolicy policy = ConflictPolicy.Overwrite, bool move = false)
    {
        var src = Path.GetFullPath(sourceRoot).TrimEnd('\\', '/');
        var dst = Path.GetFullPath(destRoot).TrimEnd('\\', '/');
        var job = new TransferJob
        {
            SourceRoot = src,
            DestRoot = dst,
            Policy = policy,
            Move = move
        };

        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System
        };

        foreach (var file in Directory.EnumerateFiles(src, "*", opts))
        {
            var rel = Path.GetRelativePath(src, file);
            long len = 0;
            try { len = new FileInfo(file).Length; } catch { }
            job.Items.Add(new TransferItem
            {
                SourcePath = file,
                DestPath = Path.Combine(dst, rel),
                Length = len
            });
            job.TotalBytes += len;
        }

        // 单文件直接传路径时（sourceRoot 是文件），工厂另外处理
        return job;
    }

    public static TransferJob CreateFromFiles(IEnumerable<string> files, string destRoot)
    {
        var job = new TransferJob { DestRoot = Path.GetFullPath(destRoot) };
        foreach (var f in files)
        {
            var fi = new FileInfo(f);
            job.Items.Add(new TransferItem
            {
                SourcePath = fi.FullName,
                DestPath = Path.Combine(job.DestRoot, fi.Name),
                Length = fi.Length
            });
            job.TotalBytes += fi.Length;
        }
        return job;
    }
}

/// <summary>
/// 本地文件传输引擎：
/// - 多文件并行 + 大缓冲流式读写
/// - 同盘移动走 File.Move 快速路径（跨盘为 复制+校验+删除）
/// - 可选 SHA-256 校验
/// - 冲突策略：覆盖 / 跳过 / 重命名
/// </summary>
public sealed class TransferEngine
{
    private readonly SpeedMeter _meter = new();

    public async Task<TransferStatus> RunAsync(
        TransferJob job, IProgress<TransferProgress>? progress, CancellationToken ct)
    {
        long lastReport = 0;
        void Report(bool force = false)
        {
            if (!force)
            {
                var now = Environment.TickCount64;
                var prev = Interlocked.Read(ref lastReport);
                if (now - prev < 100) return;
                if (Interlocked.CompareExchange(ref lastReport, now, prev) != prev) return;
            }
            progress?.Report(new TransferProgress
            {
                Done = job.Done,
                Total = Math.Max(job.TotalBytes, job.Done),
                SpeedBps = _meter.Bps,
                FilesDone = job.FilesDone,
                FilesTotal = job.Items.Count,
                Status = job.Status
            });
        }

        try
        {
            job.Status = TransferStatus.Running;
            job.Error = null;
            Report(force: true);

            int next = -1;
            int workers = Math.Max(1, Math.Min(job.FileParallelism, Math.Max(1, job.Items.Count)));
            var tasks = new List<Task>(workers);
            for (int w = 0; w < workers; w++)
            {
                tasks.Add(Task.Run(async () =>
                {
                    while (true)
                    {
                        int i = Interlocked.Increment(ref next);
                        if (i >= job.Items.Count) break;
                        await TransferItemAsync(job, job.Items[i], Report, ct);
                    }
                }, ct));
            }
            await Task.WhenAll(tasks);

            if (job.Items.Any(i => i.Status == TransferItemStatus.Failed))
            {
                job.Status = TransferStatus.Error;
                job.Error = "部分文件传输失败";
            }
            else
            {
                job.Status = TransferStatus.Completed;
            }
            Report(force: true);
            return job.Status;
        }
        catch (OperationCanceledException)
        {
            job.Status = TransferStatus.Paused;
            Report(force: true);
            return job.Status;
        }
        catch (Exception ex)
        {
            job.Status = TransferStatus.Error;
            job.Error = ex.Message;
            Report(force: true);
            return job.Status;
        }
    }

    private async Task TransferItemAsync(TransferJob job, TransferItem item, Action<bool> report, CancellationToken ct)
    {
        try
        {
            if (!File.Exists(item.SourcePath))
            {
                item.Status = TransferItemStatus.Skipped;
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(item.DestPath)!);

            // 冲突处理
            if (File.Exists(item.DestPath))
            {
                switch (job.Policy)
                {
                    case ConflictPolicy.Skip:
                        item.Done = item.Length;
                        item.Status = TransferItemStatus.Skipped;
                        report(true);
                        return;
                    case ConflictPolicy.Rename:
                        item.DestPath = UniquePath(item.DestPath);
                        break;
                }
            }

            // 同盘移动：秒级 File.Move
            if (job.Move && SameVolume(item.SourcePath, item.DestPath))
            {
                File.Move(item.SourcePath, item.DestPath, overwrite: job.Policy == ConflictPolicy.Overwrite);
                item.Done = item.Length;
                item.Status = TransferItemStatus.Done;
                report(true);
                return;
            }

            await CopyFileAsync(job, item, report, ct);

            if (job.Verify)
            {
                var h1 = await HashFileAsync(item.SourcePath, ct);
                var h2 = await HashFileAsync(item.DestPath, ct);
                if (!h1.SequenceEqual(h2))
                    throw new IOException($"哈希校验不符：{item.SourcePath}");
            }

            if (job.Move)
            {
                try { File.Delete(item.SourcePath); } catch { }
            }

            item.Status = TransferItemStatus.Done;
            report(true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            item.Status = TransferItemStatus.Failed;
            item.Error = ex.Message;
        }
    }

    private async Task CopyFileAsync(TransferJob job, TransferItem item, Action<bool> report, CancellationToken ct)
    {
        const int minBuf = 256 * 1024;
        int bufSize = Math.Max(minBuf, job.BufferSize);
        var buffer = ArrayPool<byte>.Shared.Rent(bufSize);
        try
        {
            await using var src = new FileStream(item.SourcePath, FileMode.Open, FileAccess.Read,
                FileShare.Read, bufSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var dst = new FileStream(item.DestPath, FileMode.Create, FileAccess.Write,
                FileShare.None, bufSize, FileOptions.Asynchronous);
            int n;
            while ((n = await src.ReadAsync(buffer.AsMemory(0, bufSize), ct)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, n), ct);
                item.Done += n;
                _meter.Add(n);
                report(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool SameVolume(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetPathRoot(Path.GetFullPath(a)),
                Path.GetPathRoot(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string UniquePath(string path)
    {
        var dir = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (int i = 1; i < 10000; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
        return path;
    }

    public static async Task<byte[]> HashFileAsync(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var sha = SHA256.Create();
        return await sha.ComputeHashAsync(fs, ct);
    }
}
