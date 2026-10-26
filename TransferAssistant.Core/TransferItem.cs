namespace TransferAssistant.Core;

public sealed record TransferItem(
    Guid Id,
    string Kind,
    string Sender,
    string? Text,
    string? FileName,
    long Size,
    DateTimeOffset CreatedAt,
    string Status,
    string Transport,
    string? Sha256 = null);

public sealed record TextRequest(string Text, string Sender);

public sealed record DeviceInfo(string Id, string Name);
public sealed record DirectFileRequest(Guid Id, string FileName, long Size, string Sha256);
