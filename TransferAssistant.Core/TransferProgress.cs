namespace TransferAssistant.Core;

// Snapshot handed to UI progress callbacks.
// - Transferred/Total: payload bytes moved so far and the expected payload size (0 = unknown).
// - Resumed: bytes that were already present when this attempt started (upload session reuse or
//   a leftover .partial download).
// - Compressed: wire bytes actually sent for the compressed portion, 0 when compression was not
//   measurable (legacy single-request uploads).
// - Legacy: true when the server only served the pre-v2 single-request endpoint.
public sealed record TransferProgress(
    long Transferred,
    long Total,
    long Resumed = 0,
    long Compressed = 0,
    bool Legacy = false)
{
    private const double ByteUnits = 1024d;
    // The server compares this many bytes per v2 chunk; surfaced so the UI can show chunk counts.
    public const int DefaultChunkSize = 4 * 1024 * 1024;

    /// <summary>Approximate completion in the 0..1 range.</summary>
    public double Fraction => Total <= 0 ? 0 : Math.Clamp((double)Transferred / Total, 0, 1);

    /// <summary>True when this attempt resumed work that an earlier attempt had already done.</summary>
    public bool HasResume => Resumed > 0 && Total > 0;

    /// <summary>How far an earlier attempt had already got, in the 0..1 range.</summary>
    public double ResumeFraction => Total <= 0 ? 0 : Math.Clamp((double)Resumed / Total, 0, 1);

    public string FormatTransferred() => $"{FormatBytes(Transferred)} / {FormatBytes(Total)}";

    public string FormatChunks(int chunkSize)
    {
        if (Total <= 0 || chunkSize <= 0) return "";
        var count = (Total + chunkSize - 1) / chunkSize;
        var done = Math.Min(count, (Transferred + chunkSize - 1) / chunkSize);
        return $"{done:#,0} / {count:#,0} 块";
    }

    public static string FormatBytes(long bytes)
    {
        var value = Math.Max(0, bytes);
        if (value < ByteUnits) return value + " B";
        if (value < ByteUnits * ByteUnits) return (value / ByteUnits).ToString("F1") + " KB";
        if (value < ByteUnits * ByteUnits * ByteUnits) return (value / ByteUnits / ByteUnits).ToString("F1") + " MB";
        return (value / ByteUnits / ByteUnits / ByteUnits).ToString("F2") + " GB";
    }

    public static string FormatSpeed(double bytesPerSecond) =>
        bytesPerSecond <= 0 ? "" : FormatBytes((long)bytesPerSecond) + "/s";

    public static string FormatRemaining(long remainingBytes, double bytesPerSecond)
    {
        if (remainingBytes <= 0 || bytesPerSecond <= 0) return "";
        var seconds = (long)Math.Ceiling(remainingBytes / bytesPerSecond);
        if (seconds < 60) return $"剩 {seconds} 秒";
        var minutes = seconds / 60;
        return minutes < 60 ? $"剩 {minutes} 分 {seconds % 60} 秒" : $"剩 {minutes / 60} 时 {minutes % 60} 分";
    }
}
