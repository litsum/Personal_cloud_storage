using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using TransferAssistant.Core;

namespace TransferAssistant.Server;

internal sealed class UploadException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

internal sealed class UploadManager
{
    public const int ChunkSize = 4 * 1024 * 1024;
    private const int MaximumChunks = 4096;
    private const int CopyBufferSize = 128 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _storage;
    private readonly string _root;
    private readonly long _maxFileBytes;
    private readonly long _roomQuotaBytes;
    private readonly long _minFreeBytes;
    private readonly TimeSpan _ttl;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<Guid, UploadSession> _sessions = new();

    public UploadManager(
        string storage,
        long maxFileBytes,
        long roomQuotaBytes,
        long minFreeBytes,
        TimeSpan ttl,
        ILogger logger)
    {
        _storage = storage;
        _root = Path.Combine(storage, "uploads");
        _maxFileBytes = maxFileBytes;
        _roomQuotaBytes = roomQuotaBytes;
        _minFreeBytes = minFreeBytes;
        _ttl = ttl;
        _logger = logger;
        Directory.CreateDirectory(_root);
        Load();
    }

    public long MaxFileBytes => _maxFileBytes;
    public int DefaultChunkSize => ChunkSize;
    public long RoomQuotaBytes => _roomQuotaBytes;

    public long ActiveBytes(string roomId) =>
        _sessions.Values.Where(session => session.RoomId == roomId && !session.IsExpired).Sum(session => session.Size);

    public UploadSessionInfo Init(Room room, UploadInitRequest request, string sender = "")
    {
        ArgumentNullException.ThrowIfNull(request);
        var fileName = Path.GetFileName(request.FileName ?? string.Empty);
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > 255)
            throw new UploadException(StatusCodes.Status400BadRequest, "A non-empty file name is required.");
        if (request.Size < 0 || request.Size > _maxFileBytes)
            throw new UploadException(StatusCodes.Status413PayloadTooLarge, "The file exceeds the configured relay limit.");
        if (request.Sha256 is not { Length: 64 } || !request.Sha256.All(Uri.IsHexDigit))
            throw new UploadException(StatusCodes.Status400BadRequest, "A 64-character hex SHA-256 is required.");

        var hash = request.Sha256.ToUpperInvariant();

        // File-level deduplication: a byte-identical relay file already in this room is reused
        // instead of transferred and stored again.
        if (room.FindByHash(hash) is { Kind: "file", Transport: "中继" } existing &&
            existing.Size == request.Size &&
            File.Exists(Path.Combine(_storage, existing.Id.ToString("N"))))
        {
            return new UploadSessionInfo(Guid.Empty, existing.FileName ?? fileName, existing.Size, hash,
                0, 0, existing.Size, [], DateTimeOffset.UtcNow, true, existing);
        }

        var active = _sessions.Values.FirstOrDefault(session =>
            session.RoomId == room.Id &&
            session.Sha256 == hash &&
            session.Size == request.Size &&
            session.FileName == fileName &&
            !session.IsExpired);
        if (active is not null)
            return ToInfo(active);

        var totalChunks = request.Size == 0 ? 0 : (int)((request.Size + ChunkSize - 1) / ChunkSize);
        if (totalChunks > MaximumChunks)
            throw new UploadException(StatusCodes.Status413PayloadTooLarge, "The file requires too many chunks.");

        EnsureCapacity(room, request.Size);

        var id = Guid.NewGuid();
        var directory = Path.Combine(_root, id.ToString("N"));
        Directory.CreateDirectory(directory);
        var session = new UploadSession
        {
            Id = id,
            RoomId = room.Id,
            Sender = string.IsNullOrWhiteSpace(request.Sender) ? sender : request.Sender,
            FileName = fileName,
            Size = request.Size,
            Sha256 = hash,
            ChunkSize = ChunkSize,
            TotalChunks = totalChunks,
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow + _ttl,
            Directory = directory
        };
        SaveMetadata(session);
        _sessions[id] = session;
        _logger.LogInformation("Upload {UploadId} initialized for room {RoomId}: {FileName} ({Size} bytes)",
            id, room.Id, fileName, request.Size);
        return ToInfo(session);
    }

    public UploadSessionInfo Get(Room room, Guid uploadId)
    {
        var session = Find(room, uploadId);
        return ToInfo(session);
    }

    public async Task<UploadChunkResult> PutChunkAsync(
        Room room, Guid uploadId, int index, HttpContext context, CancellationToken cancellationToken)
    {
        var session = Find(room, uploadId);
        if (index < 0 || index >= session.TotalChunks)
            throw new UploadException(StatusCodes.Status400BadRequest, "Chunk index is out of range.");

        var expectedLength = index == session.TotalChunks - 1
            ? session.Size - (long)index * session.ChunkSize
            : session.ChunkSize;
        var chunkPath = session.ChunkPath(index);

        if (File.Exists(chunkPath))
        {
            var existing = await HashFileAsync(chunkPath, cancellationToken);
            if (existing.Length == expectedLength &&
                (context.Request.Headers["X-Chunk-Sha256"].ToString() is not { Length: 64 } supplied ||
                 string.Equals(existing.Hash, supplied, StringComparison.OrdinalIgnoreCase)))
            {
                return new UploadChunkResult(index, existing.Length, existing.Hash, true);
            }
            throw new UploadException(StatusCodes.Status409Conflict, "A different chunk already exists at this index.");
        }

        var temporaryPath = chunkPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            long length = 0;
            string hash;
            await using (var target = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                Stream source = context.Request.Body;
                GZipStream? gzip = null;
                if (context.Request.Headers.ContentEncoding.ToString().Contains("gzip", StringComparison.OrdinalIgnoreCase))
                {
                    gzip = new GZipStream(source, CompressionMode.Decompress, leaveOpen: true);
                    source = gzip;
                }
                try
                {
                    using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = new byte[CopyBufferSize];
                    int count;
                    while ((count = await source.ReadAsync(buffer, cancellationToken)) != 0)
                    {
                        length += count;
                        if (length > expectedLength)
                            throw new UploadException(StatusCodes.Status400BadRequest, "Chunk is larger than expected.");
                        await target.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                        digest.AppendData(buffer, 0, count);
                    }
                    hash = Convert.ToHexString(digest.GetHashAndReset());
                }
                finally
                {
                    if (gzip is not null) await gzip.DisposeAsync();
                }
            }

            if (length != expectedLength)
                throw new UploadException(StatusCodes.Status400BadRequest, "Chunk is shorter than expected.");

            var suppliedHash = context.Request.Headers["X-Chunk-Sha256"].ToString();
            if (suppliedHash is { Length: > 0 } &&
                !string.Equals(hash, suppliedHash, StringComparison.OrdinalIgnoreCase))
                throw new UploadException(StatusCodes.Status400BadRequest, "Chunk SHA-256 does not match.");

            File.Move(temporaryPath, chunkPath, overwrite: false);
            lock (session.MetadataGate)
            {
                session.Touch(_ttl);
                SaveMetadata(session);
            }
            return new UploadChunkResult(index, length, hash, false);
        }
        catch (InvalidDataException)
        {
            TryDelete(temporaryPath);
            throw new UploadException(StatusCodes.Status400BadRequest, "Compressed chunk data is invalid.");
        }
        catch
        {
            TryDelete(temporaryPath);
            throw;
        }
    }

    public async Task<UploadCompleteResult> CompleteAsync(Room room, Guid uploadId)
    {
        var session = Find(room, uploadId);
        await session.Gate.WaitAsync();
        try
        {
            if (session.IsExpired)
                throw new UploadException(StatusCodes.Status410Gone, "The upload session has expired.");

            // Another upload may have completed while this session was in flight. Reuse the
            // existing item instead of adding a duplicate room record.
            if (room.FindByHash(session.Sha256) is { Kind: "file", Transport: "中继" } existing &&
                existing.Size == session.Size)
            {
                RemoveSession(session);
                return new UploadCompleteResult(existing, true);
            }

            // The current session's reserved bytes are already part of ActiveBytes; subtract
            // them before adding the completed file, otherwise an upload near the quota would
            // be rejected against itself.
            var otherActiveBytes = ActiveBytes(room.Id) - session.Size;
            if (room.UsedBytes + otherActiveBytes + session.Size > _roomQuotaBytes)
                throw new UploadException(StatusCodes.Status507InsufficientStorage,
                    "The room quota would be exceeded by this file.");

            for (var index = 0; index < session.TotalChunks; index++)
            {
                var expected = index == session.TotalChunks - 1
                    ? session.Size - (long)index * session.ChunkSize
                    : session.ChunkSize;
                var path = session.ChunkPath(index);
                if (!File.Exists(path) || new FileInfo(path).Length != expected)
                    throw new UploadException(StatusCodes.Status409Conflict, "The upload is not complete.");
            }

            var itemId = Guid.NewGuid();
            var finalPath = Path.Combine(_storage, itemId.ToString("N"));
            var temporaryPath = finalPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                string hash;
                await using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                using (var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    var buffer = new byte[CopyBufferSize];
                    for (var index = 0; index < session.TotalChunks; index++)
                    {
                        await using var input = new FileStream(session.ChunkPath(index), FileMode.Open, FileAccess.Read,
                            FileShare.Read, CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        int count;
                        while ((count = await input.ReadAsync(buffer)) != 0)
                        {
                            await output.WriteAsync(buffer.AsMemory(0, count));
                            digest.AppendData(buffer, 0, count);
                        }
                    }
                    hash = Convert.ToHexString(digest.GetHashAndReset());
                }

                if (!string.Equals(hash, session.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new UploadException(StatusCodes.Status409Conflict, "The completed file SHA-256 does not match.");
                File.Move(temporaryPath, finalPath, overwrite: false);

                var item = new TransferItem(itemId, "file", session.Sender, null, session.FileName, session.Size,
                    DateTimeOffset.UtcNow, "已传至服务器", "中继", hash);
                if (!room.TryAdd(item))
                {
                    TryDelete(finalPath);
                    throw new UploadException(StatusCodes.Status507InsufficientStorage,
                        "The room quota would be exceeded by this file.");
                }

                RemoveSession(session);
                _logger.LogInformation("Upload {UploadId} completed as item {ItemId} ({Size} bytes)",
                    uploadId, itemId, session.Size);
                return new UploadCompleteResult(item, false);
            }
            catch
            {
                TryDelete(temporaryPath);
                throw;
            }
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public bool Cancel(Room room, Guid uploadId)
    {
        if (!_sessions.TryGetValue(uploadId, out var session) || session.RoomId != room.Id) return false;
        RemoveSession(session);
        return true;
    }

    public int CleanupExpired()
    {
        var removed = 0;
        foreach (var session in _sessions.Values)
        {
            if (!session.IsExpired) continue;
            if (RemoveSession(session)) removed++;
        }
        return removed;
    }

    private UploadSession Find(Room room, Guid uploadId)
    {
        if (!_sessions.TryGetValue(uploadId, out var session) || session.RoomId != room.Id)
            throw new UploadException(StatusCodes.Status404NotFound, "Upload session was not found.");
        if (session.IsExpired)
            throw new UploadException(StatusCodes.Status410Gone, "The upload session has expired.");
        return session;
    }

    private void EnsureCapacity(Room room, long size)
    {
        if (room.UsedBytes + ActiveBytes(room.Id) + size > _roomQuotaBytes)
            throw new UploadException(StatusCodes.Status507InsufficientStorage,
                "The room quota would be exceeded by this upload.");
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(_storage));
            if (root is { Length: > 0 })
            {
                var available = new DriveInfo(root).AvailableFreeSpace;
                if (available < _minFreeBytes + size)
                    throw new UploadException(StatusCodes.Status507InsufficientStorage,
                        "The server does not have enough free disk space.");
            }
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Could not read free disk space for {Storage}", _storage);
        }
    }

    private UploadSessionInfo ToInfo(UploadSession session) =>
        new(session.Id, session.FileName, session.Size, session.Sha256, session.ChunkSize, session.TotalChunks,
            session.UploadedBytes(), session.UploadedChunks(), session.ExpiresAt);

    private void Load()
    {
        foreach (var directory in Directory.EnumerateDirectories(_root))
        {
            var metadataPath = Path.Combine(directory, "session.json");
            if (!File.Exists(metadataPath)) continue;
            try
            {
                var metadata = JsonSerializer.Deserialize<UploadSessionMetadata>(File.ReadAllText(metadataPath), JsonOptions);
                if (metadata is null || metadata.UploadId == Guid.Empty || metadata.Size < 0 ||
                    metadata.ChunkSize <= 0 || metadata.TotalChunks < 0) continue;
                var session = new UploadSession
                {
                    Id = metadata.UploadId,
                    RoomId = metadata.RoomId,
                    Sender = metadata.Sender ?? string.Empty,
                    FileName = metadata.FileName,
                    Size = metadata.Size,
                    Sha256 = metadata.Sha256,
                    ChunkSize = metadata.ChunkSize,
                    TotalChunks = metadata.TotalChunks,
                    CreatedAt = metadata.CreatedAt,
                    ExpiresAt = metadata.ExpiresAt,
                    Directory = directory
                };
                if (session.IsExpired)
                {
                    TryDeleteDirectory(directory);
                    continue;
                }
                _sessions[session.Id] = session;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                _logger.LogWarning(exception, "Could not restore upload session from {Directory}", directory);
            }
        }
    }

    private void SaveMetadata(UploadSession session)
    {
        var metadata = new UploadSessionMetadata(session.Id, session.RoomId, session.Sender, session.FileName, session.Size,
            session.Sha256, session.ChunkSize, session.TotalChunks, session.CreatedAt, session.ExpiresAt);
        var path = Path.Combine(session.Directory, "session.json");
        var temporary = path + ".tmp";
        lock (session.MetadataGate)
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(metadata, JsonOptions));
            File.Move(temporary, path, true);
        }
    }

    private bool RemoveSession(UploadSession session)
    {
        if (!_sessions.TryRemove(session.Id, out _)) return false;
        TryDeleteDirectory(session.Directory);
        return true;
    }

    private static async Task<(long Length, string Hash)> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return (stream.Length, Convert.ToHexString(hash));
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

internal sealed class UploadSession
{
    public Guid Id { get; init; }
    public string RoomId { get; init; } = string.Empty;
    public string Sender { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public long Size { get; init; }
    public string Sha256 { get; init; } = string.Empty;
    public int ChunkSize { get; init; }
    public int TotalChunks { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; internal set; }
    public string Directory { get; init; } = string.Empty;
    public SemaphoreSlim Gate { get; } = new(1, 1);
    public object MetadataGate { get; } = new();
    public DateTimeOffset LastActivity { get; private set; } = DateTimeOffset.UtcNow;

    public bool IsExpired => DateTimeOffset.UtcNow > ExpiresAt;
    public void Touch(TimeSpan ttl)
    {
        LastActivity = DateTimeOffset.UtcNow;
        ExpiresAt = LastActivity + ttl;
    }
    public string ChunkPath(int index) => Path.Combine(Directory, $"chunk-{index:D5}.bin");

    public int[] UploadedChunks()
    {
        var chunks = new List<int>();
        for (var index = 0; index < TotalChunks; index++)
            if (File.Exists(ChunkPath(index))) chunks.Add(index);
        return [.. chunks];
    }

    public long UploadedBytes()
    {
        long bytes = 0;
        for (var index = 0; index < TotalChunks; index++)
        {
            var path = ChunkPath(index);
            if (File.Exists(path)) bytes += new FileInfo(path).Length;
        }
        return bytes;
    }
}

internal sealed record UploadSessionMetadata(
    Guid UploadId,
    string RoomId,
    string? Sender,
    string FileName,
    long Size,
    string Sha256,
    int ChunkSize,
    int TotalChunks,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt);
