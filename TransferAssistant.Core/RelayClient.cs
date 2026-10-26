using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;

namespace TransferAssistant.Core;

public sealed class RelayClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _enableChunkedUpload;
    private bool? _chunkedSupported;
    public string DeviceId { get; }

    public RelayClient(string serverUrl, string key, string deviceId, string? certificateSha256 = null,
        bool enableChunkedUpload = true, bool enableHttp3 = false)
    {
        var baseAddress = ParseBaseAddress(serverUrl);
        _enableChunkedUpload = enableChunkedUpload;
        var handler = new HttpClientHandler();
        try
        {
            if (!string.IsNullOrWhiteSpace(certificateSha256))
            {
                var expected = certificateSha256.Replace(":", "", StringComparison.Ordinal).Trim();
                if (expected.Length != 64 || !expected.All(Uri.IsHexDigit))
                    throw new ArgumentException("证书 SHA-256 指纹格式不正确");
                handler.ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
                    certificate is not null && string.Equals(
                        Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())), expected,
                        StringComparison.OrdinalIgnoreCase);
            }
            var client = new HttpClient(
                enableHttp3 && baseAddress.Scheme == Uri.UriSchemeHttps
                    ? new Http3RequestHandler(handler)
                    : handler)
            {
                BaseAddress = baseAddress,
                Timeout = TimeSpan.FromMinutes(30)
            };
            try
            {
                client.DefaultRequestHeaders.Add("X-Transfer-Key", TransferIdentity.KeyDigest(key));
                client.DefaultRequestHeaders.Add("X-Device-Id", deviceId);
                // HTTP/3 is requested explicitly; Http3RequestHandler sets RequestVersionExact so a
                // failed QUIC negotiation is visible instead of silently downgrading.
            }
            catch
            {
                client.Dispose();
                throw;
            }
            _http = client;
        }
        catch
        {
            handler.Dispose();
            throw;
        }
        DeviceId = deviceId;
    }

    // 只接受绝对 HTTP(S) 地址；HTTP 仅允许回环或私有网段，避免密钥摘要明文上公网。
    private static Uri ParseBaseAddress(string serverUrl)
    {
        if (!Uri.TryCreate(serverUrl?.Trim() ?? string.Empty, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") ||
            string.IsNullOrEmpty(uri.Host))
            throw new ArgumentException("服务地址必须是 HTTP 或 HTTPS URL");
        if (uri.Scheme == "http" && !IsPrivateHost(uri.Host))
            throw new ArgumentException("公网服务地址必须使用 HTTPS");
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("服务地址不能包含查询参数或片段");
        return uri;
    }

    private static bool IsPrivateHost(string host)
    {
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (!IPAddress.TryParse(host, out var address)) return false;
        if (IPAddress.IsLoopback(address)) return true;
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 && (bytes[0] == 10 ||
            bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
            bytes[0] == 192 && bytes[1] == 168);
    }

    public async Task WatchAsync(Func<Task> onChanged, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var response = await _http.GetAsync("api/events", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var reader = new StreamReader(stream);
                string? line;
                while ((line = await reader.ReadLineAsync(cancellationToken)) is not null)
                {
                    if (line.StartsWith("data:", StringComparison.Ordinal)) await onChanged();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception) { }
            try { await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    public async Task<IReadOnlyList<TransferItem>> GetItemsAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _http.GetAsync("api/items", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<TransferItem>>(cancellationToken) ?? [];
    }

    public async Task<TransferItem> SendTextAsync(string text, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsJsonAsync("api/text", new TextRequest(text, DeviceId), cancellationToken);
        response.EnsureSuccessStatusCode();
        return await ReadItemAsync(response, cancellationToken);
    }

    public async Task<TransferItem> SendFileAsync(string path, IProgress<TransferProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (_enableChunkedUpload && await IsChunkedUploadSupportedAsync(cancellationToken))
        {
            try
            {
                return await SendFileChunkedAsync(path, progress, cancellationToken);
            }
            catch (ChunkedUploadUnavailableException)
            {
                // A server or intermediate proxy may hide the v2 routes while still serving the
                // original single-request endpoint. Fall back without losing the upload.
            }
        }
        return await SendFileLegacyAsync(path, progress, cancellationToken);
    }

    private async Task<TransferItem> SendFileLegacyAsync(string path, IProgress<TransferProgress>? progress, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        using var content = new ProgressStreamContent(stream, progress);
        content.Headers.ContentType = new("application/octet-stream");
        using var response = await _http.PostAsync("api/files?name=" + Uri.EscapeDataString(Path.GetFileName(path)), content, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await ReadItemAsync(response, cancellationToken);
    }

    private async Task<bool> IsChunkedUploadSupportedAsync(CancellationToken cancellationToken)
    {
        if (_chunkedSupported is bool known) return known;
        try
        {
            using var response = await _http.GetAsync("api/v2/capabilities", cancellationToken);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                _chunkedSupported = false;
                return false;
            }
            response.EnsureSuccessStatusCode();
            var capabilities = await response.Content.ReadFromJsonAsync<ServerCapabilities>(cancellationToken);
            _chunkedSupported = capabilities is { ChunkedUpload: true };
            return _chunkedSupported.Value;
        }
        catch (HttpRequestException exception) when (exception.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            _chunkedSupported = false;
            return false;
        }
    }

    private async Task<TransferItem> SendFileChunkedAsync(string path, IProgress<TransferProgress>? progress, CancellationToken cancellationToken)
    {
        var file = new FileInfo(path);
        await using (var hashStream = File.OpenRead(path))
        {
            var fullHash = Convert.ToHexString(await SHA256.HashDataAsync(hashStream, cancellationToken));
            using var initResponse = await _http.PostAsJsonAsync("api/v2/uploads",
                new UploadInitRequest(file.Name, file.Length, fullHash), cancellationToken);
            if (initResponse.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                throw new ChunkedUploadUnavailableException();
            initResponse.EnsureSuccessStatusCode();
            var session = await initResponse.Content.ReadFromJsonAsync<UploadSessionInfo>(cancellationToken)
                ?? throw new InvalidDataException("服务端返回了无效的上传会话");
            if (session.Deduplicated && session.Item is not null)
            {
                progress?.Report(new TransferProgress(session.Size, session.Size, session.UploadedBytes));
                return session.Item;
            }

            var uploaded = new HashSet<int>(session.UploadedChunks);
            var missing = Enumerable.Range(0, session.TotalChunks).Where(index => !uploaded.Contains(index)).ToArray();
            var state = new ChunkedUploadState(file, session.ChunkSize, session.UploadedBytes, session.Size, cancellationToken)
            {
                SessionId = session.UploadId
            };
            if (missing.Length == 0)
            {
                // Every chunk is already on the server; report the resumed position before
                // completing so the UI can show where this attempt picked up.
                progress?.Report(new TransferProgress(state.Uploaded, state.Size, state.Uploaded));
            }
            else
            {
                await UploadChunksAdaptiveAsync(state, missing, progress);
            }

            using var completeResponse = await _http.PostAsJsonAsync($"api/v2/uploads/{session.UploadId}/complete",
                new { }, cancellationToken);
            if (completeResponse.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                throw new ChunkedUploadUnavailableException();
            completeResponse.EnsureSuccessStatusCode();
            var completed = await completeResponse.Content.ReadFromJsonAsync<UploadCompleteResult>(cancellationToken)
                ?? throw new InvalidDataException("服务端返回了无效的上传结果");
            progress?.Report(new TransferProgress(state.Size, state.Size, state.Resumed));
            return completed.Item;
        }
    }

    private async Task UploadChunksAdaptiveAsync(ChunkedUploadState state, int[] missing, IProgress<TransferProgress>? progress)
    {
        // Batch-level adaptation keeps the implementation deterministic: grow the batch while
        // the link sustains throughput, shrink it when a batch is slow or an RTT-sensitive
        // failure occurs. A single chunk failure is retried inside UploadChunkAsync.
        var cursor = 0;
        var target = Math.Clamp(Environment.ProcessorCount, 2, 4);
        target = Math.Min(target, missing.Length);
        double previousThroughput = 0;
        while (cursor < missing.Length)
        {
            var take = Math.Min(target, missing.Length - cursor);
            var batch = new int[take];
            Array.Copy(missing, cursor, batch, 0, take);
            var stopwatch = Stopwatch.StartNew();
            try
            {
                await Task.WhenAll(batch.Select(index => UploadChunkAsync(state, index, progress)));
            }
            catch
            {
                target = Math.Max(1, target - 1);
                throw;
            }
            stopwatch.Stop();
            var batchBytes = batch.Sum(index => state.ChunkLength(index));
            var throughput = stopwatch.Elapsed.TotalSeconds > 0
                ? batchBytes / stopwatch.Elapsed.TotalSeconds
                : 0;
            if (stopwatch.Elapsed > TimeSpan.FromSeconds(8) ||
                previousThroughput > 0 && throughput < previousThroughput * 0.65)
                target = Math.Max(1, target - 1);
            else if (target < 8)
                target++;
            previousThroughput = throughput;
            cursor += take;
        }
    }

    private async Task UploadChunkAsync(ChunkedUploadState state, int index, IProgress<TransferProgress>? progress)
    {
        var (raw, hash) = await ReadChunkAsync(state, index);
        var compressed = TryCompress(raw);
        var body = compressed ?? raw;
        Exception? lastError = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            state.CancellationToken.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Put,
                $"api/v2/uploads/{state.SessionId}/chunks/{index}");
            var content = new ByteArrayContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            content.Headers.Add("X-Chunk-Sha256", hash);
            if (compressed is not null) content.Headers.ContentEncoding.Add("gzip");
            request.Content = content;
            try
            {
                using var response = await _http.SendAsync(request, state.CancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    state.AddUploaded(raw.Length);
                    progress?.Report(state.Snapshot(compressed is null ? 0 : body.Length));
                    return;
                }
                if (response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
                    (int)response.StatusCode >= 500)
                    throw new HttpRequestException($"分块上传失败 ({(int)response.StatusCode})", null, response.StatusCode);
                response.EnsureSuccessStatusCode();
            }
            catch (OperationCanceledException) when (state.CancellationToken.IsCancellationRequested) { throw; }
            catch (HttpRequestException exception) when (
                exception.StatusCode is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
                (int?)exception.StatusCode >= 500)
            {
                lastError = exception;
            }
            catch (Exception exception) when (exception is TaskCanceledException or IOException)
            {
                lastError = exception;
            }
            if (attempt < 3)
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), state.CancellationToken);
        }
        throw new IOException("分块上传重试失败", lastError);
    }

    private static async Task<(byte[] Raw, string Hash)> ReadChunkAsync(ChunkedUploadState state, int index)
    {
        var offset = (long)index * state.ChunkSize;
        var length = state.ChunkLength(index);
        var buffer = new byte[length];
        await using var stream = new FileStream(state.File.FullName, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess);
        stream.Seek(offset, SeekOrigin.Begin);
        var read = 0;
        while (read < length)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(read, length - read), state.CancellationToken);
            if (count == 0) throw new IOException("文件在传输过程中被截断");
            read += count;
        }
        return (buffer, Convert.ToHexString(SHA256.HashData(buffer)));
    }

    private static byte[]? TryCompress(byte[] raw)
    {
        if (raw.Length < 1024) return null;
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(raw);
        var compressed = output.ToArray();
        return compressed.Length < raw.Length * 0.95 ? compressed : null;
    }

    private sealed class ChunkedUploadState(
        FileInfo file, int chunkSize, long uploadedBytes, long size, CancellationToken cancellationToken)
    {
        private long _uploaded = uploadedBytes;
        private long _compressed;
        public FileInfo File { get; } = file;
        public int ChunkSize { get; } = chunkSize;
        public Guid SessionId { get; set; }
        public long Size { get; } = size;
        public CancellationToken CancellationToken { get; } = cancellationToken;

        /// <summary>Bytes that were already uploaded before this attempt started.</summary>
        public long Resumed { get; } = uploadedBytes;

        public int ChunkLength(int index) =>
            index == TotalChunks - 1 ? (int)(Size - (long)index * ChunkSize) : ChunkSize;
        public int TotalChunks => Size == 0 ? 0 : (int)((Size + ChunkSize - 1) / ChunkSize);
        public long Uploaded => Interlocked.Read(ref _uploaded);
        public void AddUploaded(int count) => Interlocked.Add(ref _uploaded, count);

        /// <summary>Adds the wire size of a compressed chunk so the UI can show the real payload.</summary>
        public void AddCompressed(long count) => Interlocked.Add(ref _compressed, count);

        public TransferProgress Snapshot(long compressedChunkBytes)
        {
            if (compressedChunkBytes > 0) AddCompressed(compressedChunkBytes);
            return new TransferProgress(Uploaded, Size, Resumed, Interlocked.Read(ref _compressed));
        }
    }

    public async Task<TransferItem> PublishDirectFileAsync(Guid id, string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var file = new FileInfo(path);
        await using var input = file.OpenRead();
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(input, cancellationToken));
        using var response = await _http.PostAsJsonAsync("api/direct-files", new DirectFileRequest(id, file.Name, file.Length, hash), cancellationToken);
        response.EnsureSuccessStatusCode();
        return await ReadItemAsync(response, cancellationToken);
    }

    public async Task MarkReceivedAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var response = await _http.PostAsync($"api/items/{id}/received", null, cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    public async Task DownloadAsync(Guid id, string targetPath, IProgress<TransferProgress>? progress = null, bool markReceived = true,
        CancellationToken cancellationToken = default, string? expectedSha256 = null, long? expectedSize = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        var partialPath = targetPath + ".partial";
        var statePath = partialPath + ".json";
        if (expectedSha256 is null || expectedSize is null)
        {
            var known = (await GetItemsAsync(cancellationToken)).FirstOrDefault(value => value.Id == id);
            expectedSha256 ??= known?.Sha256;
            expectedSize ??= known?.Size;
        }

        var offset = 0L;
        if (File.Exists(partialPath) && LoadPartialState(statePath) is { } partial &&
            partial.Id == id &&
            (expectedSha256 is null || string.Equals(partial.Sha256, expectedSha256, StringComparison.OrdinalIgnoreCase)) &&
            (expectedSize is null || partial.Size == expectedSize))
        {
            offset = new FileInfo(partialPath).Length;
            if (expectedSize is long size && offset > size) offset = 0;
        }
        else
        {
            TryDeleteFile(partialPath);
            TryDeleteFile(statePath);
        }
        if (offset > 0) progress?.Report(new TransferProgress(offset, expectedSize ?? 0, offset));

        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/files/{id}");
        if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            if (expectedSize == offset && offset > 0)
            {
                await VerifyAndMoveAsync(id, partialPath, targetPath, expectedSha256, cancellationToken);
                TryDeleteFile(statePath);
                if (markReceived) await MarkReceivedAsync(id, cancellationToken);
                return;
            }
            TryDeleteFile(partialPath);
            TryDeleteFile(statePath);
            throw new IOException("服务端拒绝继续下载，已清理断点");
        }
        response.EnsureSuccessStatusCode();

        if (offset > 0 && response.StatusCode == HttpStatusCode.OK)
        {
            // A proxy stripped the Range header; restart from zero rather than appending
            // duplicate bytes.
            offset = 0;
            TryDeleteFile(partialPath);
        }
        var total = response.Content.Headers.ContentRange?.Length ?? expectedSize ?? offset;
        var resumed = offset;
        if (resumed > 0) progress?.Report(new TransferProgress(resumed, total, resumed));
        SavePartialState(statePath, new PartialDownloadState(id, expectedSha256, expectedSize));
        await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
        await using (var target = new FileStream(partialPath, offset > 0 ? FileMode.Append : FileMode.Create,
            FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            var buffer = new byte[128 * 1024];
            long copied = offset;
            int count;
            while ((count = await source.ReadAsync(buffer, cancellationToken)) != 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                copied += count;
                if (total > 0) progress?.Report(new TransferProgress(copied, total, resumed));
            }
            await target.FlushAsync(cancellationToken);
            if (total > 0 && copied != total)
                throw new IOException("文件下载不完整");
        }

        await VerifyAndMoveAsync(id, partialPath, targetPath, expectedSha256, cancellationToken);
        TryDeleteFile(statePath);
        if (markReceived) await MarkReceivedAsync(id, cancellationToken);
    }

    private async Task VerifyAndMoveAsync(Guid id, string partialPath, string targetPath, string? expectedSha256,
        CancellationToken cancellationToken)
    {
        var hash = expectedSha256;
        if (hash is null)
        {
            var item = (await GetItemsAsync(cancellationToken)).FirstOrDefault(value => value.Id == id);
            hash = item?.Sha256;
        }
        if (hash is { Length: > 0 })
        {
            await using var verify = File.OpenRead(partialPath);
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(verify, cancellationToken));
            if (!string.Equals(actual, hash, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(partialPath);
                throw new InvalidDataException("文件校验失败");
            }
        }
        File.Move(partialPath, targetPath, overwrite: true);
    }

    private static PartialDownloadState? LoadPartialState(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<PartialDownloadState>(File.ReadAllText(path))
                : null;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void SavePartialState(string path, PartialDownloadState state) =>
        File.WriteAllText(path, JsonSerializer.Serialize(state));

    private sealed record PartialDownloadState(Guid Id, string? Sha256, long? Size);

    private static async Task<TransferItem> ReadItemAsync(HttpResponseMessage response, CancellationToken cancellationToken) =>
        await response.Content.ReadFromJsonAsync<TransferItem>(cancellationToken)
            ?? throw new InvalidDataException("服务端返回了无效的传输记录");

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose() => _http.Dispose();
}

internal sealed class ChunkedUploadUnavailableException : Exception;

// HttpClient convenience methods (GetAsync, PostAsJsonAsync, ...) build their own
// HttpRequestMessage with the 1.1 default. A delegating handler is the only reliable place
// to opt every request into HTTP/3 while still allowing a lower-version fallback.
internal sealed class Http3RequestHandler(HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Version.Major < 3)
        {
            request.Version = HttpVersion.Version30;
            // HTTP/3 is explicitly requested by the caller; downgrade is not attempted so an
            // enabled client cannot silently report HTTP/2 as the negotiated protocol.
            request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        }
        return base.SendAsync(request, cancellationToken);
    }
}
