using System.Net;

namespace TransferAssistant.Core;

internal sealed class ProgressStreamContent(Stream input, IProgress<TransferProgress>? progress) : HttpContent
{
    protected override Task SerializeToStreamAsync(Stream output, TransportContext? context) =>
        SerializeToStreamAsync(output, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream output, TransportContext? context, CancellationToken cancellationToken)
    {
        var buffer = new byte[65536];
        var total = input.CanSeek ? input.Length : 0;
        long copied = 0;
        int count;
        while ((count = await input.ReadAsync(buffer, cancellationToken)) != 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
            copied += count;
            if (total > 0) progress?.Report(new TransferProgress(copied, total, Legacy: true));
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = input.Length;
        return true;
    }
}
