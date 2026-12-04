using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

public sealed record TransferFileSpec(string Id, string Name, long Size, string? Mime = null);
public sealed record TransferBeginRequest(string Id, TransferFileSpec[] Files);
public sealed record TransferCompleteRequest(long Bytes, string Sha256);

public sealed class TransferFileState
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required long ExpectedSize { get; init; }
    public long ReceivedBytes { get; set; }
    public string? Sha256 { get; set; }
    public string Status { get; set; } = "ready"; // ready | sending | uploaded | completed | cancelled | failed
    public string? FinalName { get; set; }
    public string? Error { get; set; }
    internal string? PartPath { get; set; }
}

public sealed class TransferBatchState
{
    public required string Id { get; init; }
    public required long CreatedAt { get; init; }
    public required List<TransferFileState> Files { get; init; }
}

/// <summary>
/// Safe Phone-to-PC streamed file transfer service:
/// sanitizes filenames (Windows reserved names, bidi control chars, UTF-8 byte cap),
/// streams into .phonebox-incoming/*.part with SHA-256 verification and free-space checks,
/// and publishes collision-safely into Downloads\PhoneBox (or configured TransferFolder).
/// </summary>
public sealed partial class FileTransferService
{
    internal const int MaxFilesPerBatch = 50;
    internal const long MaxFileBytes = 8L * 1024 * 1024 * 1024;
    internal const long MaxBatchBytes = 32L * 1024 * 1024 * 1024;
    private const long FreeSpaceHeadroom = 16L * 1024 * 1024;
    private const int MaxConcurrentUploads = 2;

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    [GeneratedRegex(@"^[a-fA-F0-9]{8,64}$")]
    private static partial Regex HexIdRegex();

    private readonly ConfigStore _config;
    private readonly ILogger<FileTransferService> _log;
    private readonly ConcurrentDictionary<string, TransferBatchState> _batches = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _uploadSlots = new(MaxConcurrentUploads, MaxConcurrentUploads);

    public FileTransferService(ConfigStore config, ILogger<FileTransferService> log)
    {
        _config = config;
        _log = log;
        CleanOrphanParts();
    }

    public string ResolveDestination()
    {
        var custom = _config.Get().QuickBar.TransferFolder;
        if (!string.IsNullOrWhiteSpace(custom) && Path.IsPathFullyQualified(custom))
            return custom;
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(user, "Downloads", "PhoneBox");
    }

    public object Info()
    {
        var cfg = _config.Get().QuickBar;
        return new
        {
            available = true,
            enabled = cfg.Enabled && cfg.AllowFiles,
            destination = "PhoneBox receive folder",
            limits = new { maxFiles = MaxFilesPerBatch, maxFileBytes = MaxFileBytes, maxBatchBytes = MaxBatchBytes },
        };
    }

    public IReadOnlyList<object> LocalBatches() =>
        _batches.Values
            .OrderByDescending(b => b.CreatedAt)
            .Take(10)
            .Select(b => (object)new
            {
                id = b.Id,
                createdAt = b.CreatedAt,
                files = b.Files.Select(f => new
                {
                    id = f.Id,
                    name = f.Name,
                    finalName = f.FinalName,
                    expectedSize = f.ExpectedSize,
                    receivedBytes = f.ReceivedBytes,
                    status = f.Status,
                    error = f.Error,
                }),
            })
            .ToList();

    public (TransferBatchState? Batch, string? Error) Begin(TransferBeginRequest req)
    {
        var cfg = _config.Get().QuickBar;
        if (!cfg.Enabled || !cfg.AllowFiles) return (null, "File transfers are disabled in settings");
        if (!HexIdRegex().IsMatch(req.Id ?? "")) return (null, "Invalid batch id");
        if (req.Files is not { Length: >= 1 and <= MaxFilesPerBatch })
            return (null, $"Provide 1 to {MaxFilesPerBatch} files");

        long totalBytes = 0;
        var list = new List<TransferFileState>(req.Files.Length);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var f in req.Files)
        {
            if (!HexIdRegex().IsMatch(f.Id ?? "") || !seenIds.Add(f.Id))
                return (null, "Invalid or duplicate file id");
            if (f.Size < 0 || f.Size > MaxFileBytes)
                return (null, $"File '{f.Name}' exceeds 8 GiB limit");
            totalBytes += f.Size;
            if (totalBytes > MaxBatchBytes)
                return (null, "Batch exceeds 32 GiB limit");
            list.Add(new TransferFileState
            {
                Id = f.Id,
                Name = SanitizeFileName(f.Name),
                ExpectedSize = f.Size,
            });
        }

        var dest = ResolveDestination();
        Directory.CreateDirectory(dest);
        if (!HasFreeSpace(dest, totalBytes + FreeSpaceHeadroom))
            return (null, "Not enough free disk space in receive folder");

        var batch = new TransferBatchState
        {
            Id = req.Id,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Files = list,
        };
        if (!_batches.TryAdd(batch.Id, batch)) return (null, "Batch already exists");
        return (batch, null);
    }

    public async Task<(long Bytes, string? Sha256, string? Error)> UploadAsync(string batchId, string fileId, Stream body, long? contentLength, CancellationToken ct)
    {
        if (!_batches.TryGetValue(batchId, out var batch)) return (0, null, "Unknown batch");
        var file = batch.Files.FirstOrDefault(f => string.Equals(f.Id, fileId, StringComparison.OrdinalIgnoreCase));
        if (file is null) return (0, null, "Unknown file");
        if (file.Status is not ("ready" or "failed")) return (0, null, $"Invalid file state: {file.Status}");
        if (contentLength is { } cl && (cl < 0 || cl > MaxFileBytes)) return (0, null, "Invalid content length");

        await _uploadSlots.WaitAsync(ct);
        try
        {
            var dest = ResolveDestination();
            var incomingDir = Path.Combine(dest, ".phonebox-incoming");
            Directory.CreateDirectory(incomingDir);
            var partPath = Path.Combine(incomingDir, $"{batch.Id}-{file.Id}.part");
            file.PartPath = partPath;
            file.Status = "sending";
            file.ReceivedBytes = 0;

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long sinceSpaceCheck = 0;
                while (true)
                {
                    var read = await body.ReadAsync(buffer, ct);
                    if (read == 0) break;
                    file.ReceivedBytes += read;
                    if (file.ReceivedBytes > MaxFileBytes)
                        throw new IOException("File exceeded maximum allowed size");
                    sinceSpaceCheck += read;
                    if (sinceSpaceCheck >= 8 * 1024 * 1024)
                    {
                        sinceSpaceCheck = 0;
                        if (!HasFreeSpace(dest, FreeSpaceHeadroom))
                            throw new IOException("Low disk space");
                    }
                    sha.AppendData(buffer, 0, read);
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                }
                await fs.FlushAsync(ct);
            }

            var hex = Convert.ToHexStringLower(sha.GetHashAndReset());
            file.Sha256 = hex;
            file.Status = "uploaded";
            return (file.ReceivedBytes, hex, null);
        }
        catch (Exception ex)
        {
            file.Status = "failed";
            file.Error = ex.Message;
            TryDelete(file.PartPath);
            _log.LogWarning("File upload {Batch}/{File} failed: {Msg}", batchId, fileId, ex.Message);
            return (0, null, ex.Message);
        }
        finally { _uploadSlots.Release(); }
    }

    public (string? FinalName, string? Error) Complete(string batchId, string fileId, TransferCompleteRequest? req)
    {
        if (!_batches.TryGetValue(batchId, out var batch)) return (null, "Unknown batch");
        var file = batch.Files.FirstOrDefault(f => string.Equals(f.Id, fileId, StringComparison.OrdinalIgnoreCase));
        if (file is null) return (null, "Unknown file");
        if (file.Status != "uploaded" || string.IsNullOrEmpty(file.PartPath) || !File.Exists(file.PartPath))
            return (null, "File is not uploaded");

        if (req is not null)
        {
            if (req.Bytes != file.ReceivedBytes)
                return (null, "Byte count mismatch");
            if (!string.IsNullOrEmpty(req.Sha256) && !string.Equals(req.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase))
                return (null, "SHA-256 checksum mismatch");
        }

        var dest = ResolveDestination();
        Directory.CreateDirectory(dest);
        var finalPath = UniquePath(dest, file.Name);
        File.Move(file.PartPath, finalPath, overwrite: false);
        file.FinalName = Path.GetFileName(finalPath);
        file.Status = "completed";
        _log.LogInformation("Received file from phone: {Name} ({Bytes} bytes)", file.FinalName, file.ReceivedBytes);
        return (file.FinalName, null);
    }

    public bool Cancel(string batchId)
    {
        if (!_batches.TryGetValue(batchId, out var batch)) return false;
        foreach (var f in batch.Files)
        {
            if (f.Status != "completed")
            {
                f.Status = "cancelled";
                TryDelete(f.PartPath);
            }
        }
        return true;
    }

    public static string SanitizeFileName(string? raw)
    {
        var name = Path.GetFileName((raw ?? "").Trim());
        var sb = new StringBuilder(name.Length);
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var ch in name)
        {
            // Strip control chars, bidi overrides, and invalid filename characters
            if (ch < 0x20 || ch is '\u202A' or '\u202B' or '\u202C' or '\u202D' or '\u202E' or '\u2066' or '\u2067' or '\u2068' or '\u2069')
                continue;
            sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
        }
        var cleaned = sb.ToString().Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(cleaned)) cleaned = "file";

        var stem = Path.GetFileNameWithoutExtension(cleaned);
        var ext = Path.GetExtension(cleaned);
        if (ReservedNames.Contains(stem)) cleaned = "_" + stem + ext;

        // Cap UTF-8 byte length to 180 bytes
        while (Encoding.UTF8.GetByteCount(cleaned) > 180 && stem.Length > 1)
        {
            stem = stem[..^1];
            cleaned = stem + ext;
        }
        return cleaned;
    }

    private static string UniquePath(string dir, string name)
    {
        var candidate = Path.Combine(dir, name);
        if (!File.Exists(candidate)) return candidate;
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (var i = 1; i <= 9999; i++)
        {
            var next = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(next)) return next;
        }
        return Path.Combine(dir, $"{stem}-{Guid.NewGuid():N}{ext}");
    }

    private static bool HasFreeSpace(string path, long required)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root)) return true;
            return new DriveInfo(root).AvailableFreeSpace >= required;
        }
        catch { return true; }
    }

    private void CleanOrphanParts()
    {
        try
        {
            var incoming = Path.Combine(ResolveDestination(), ".phonebox-incoming");
            if (!Directory.Exists(incoming)) return;
            foreach (var f in Directory.EnumerateFiles(incoming, "*.part")) TryDelete(f);
        }
        catch { }
    }

    private static void TryDelete(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
