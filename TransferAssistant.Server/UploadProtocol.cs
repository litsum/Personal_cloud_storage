namespace TransferAssistant.Server;

// Wire models for the resumable upload protocol. All sizes are bytes and all hashes are
// uppercase or lowercase SHA-256 hex; the server compares hashes case-insensitively.
public sealed record UploadInitRequest(string FileName, long Size, string Sha256, string? Sender = null,
    Guid? ParentId = null);

public sealed record UploadSessionInfo(
    Guid UploadId,
    string FileName,
    long Size,
    string Sha256,
    int ChunkSize,
    int TotalChunks,
    long UploadedBytes,
    int[] UploadedChunks,
    DateTimeOffset ExpiresAt,
    bool Deduplicated = false,
    TransferItem? Item = null,
    Guid? ParentId = null);

public sealed record UploadChunkResult(int Index, long Length, string Sha256, bool AlreadyPresent);

public sealed record UploadCompleteResult(TransferItem Item, bool Deduplicated);

public sealed record ServerCapabilities(
    int ApiVersion,
    bool ChunkedUpload,
    bool Compression,
    bool Deduplication,
    bool Http3,
    long MaxFileBytes,
    int ChunkSize,
    long RoomQuotaBytes);
