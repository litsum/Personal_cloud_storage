using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TransferAssistant.Core;

if (args is ["remote", var address])
{
    using var remote = new RelayClient(address, TransferIdentity.GenerateKey(), "remote-smoke", ServerDefaults.CertificateSha256);
    using var remoteEventsStop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var receivedEvents = 0;
    var remoteWatch = remote.WatchAsync(() =>
    {
        if (Interlocked.Increment(ref receivedEvents) == 1) ready.TrySetResult();
        else changed.TrySetResult();
        return Task.CompletedTask;
    }, remoteEventsStop.Token);
    await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var sent = await remote.SendTextAsync("远程测试\n<br> 保留原文");
    await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    remoteEventsStop.Cancel();
    await remoteWatch;
    var received = (await remote.GetItemsAsync()).Single(item => item.Id == sent.Id);
    Check(received.Text == sent.Text, "Remote text changed during transfer");
    var remoteSource = Path.Combine(Path.GetTempPath(), "transfer-remote-" + Guid.NewGuid().ToString("N"));
    var remoteTarget = remoteSource + ".received";
    try
    {
        var content = Enumerable.Range(0, 8192).Select(i => (byte)(i * 19)).ToArray();
        await File.WriteAllBytesAsync(remoteSource, content);
        var uploaded = await remote.SendFileAsync(remoteSource);
        await remote.DownloadAsync(uploaded.Id, remoteTarget);
        Check(content.SequenceEqual(await File.ReadAllBytesAsync(remoteTarget)), "Remote file changed during transfer");
        Console.WriteLine("PASS remote pinned HTTPS, event push, exact text and binary file transfer");
    }
    finally
    {
        if (File.Exists(remoteSource)) File.Delete(remoteSource);
        if (File.Exists(remoteTarget)) File.Delete(remoteTarget);
    }
    return;
}

Check(TransferIdentity.KeyDigest(" a ") != TransferIdentity.KeyDigest("a"), "Key whitespace was changed");
var settingsDirectory = Path.Combine(Path.GetTempPath(), "transfer-settings-" + Guid.NewGuid().ToString("N"));
var settingsPath = Path.Combine(settingsDirectory, "settings.json");
try
{
    var settings = new ClientSettingsStore(settingsPath);
    settings.Save(new ClientSettings("https://example.test", "云", true));
    Check(new ClientSettingsStore(settingsPath).Load() is { Url: "https://example.test", SavedKey: "云", RememberLogin: true }, "Saved login was not restored");
    settings.Save(new ClientSettings("https://example.test", null, false));
    Check(settings.Load() is { SavedKey: null, RememberLogin: false }, "Temporary mode retained the key");
    File.WriteAllText(settingsPath, "{\"Url\":\"http://127.0.0.1:5077\"}");
    Check(settings.Load() is { Url: "http://127.0.0.1:5077", SavedKey: null }, "Existing server settings did not migrate");
    Console.WriteLine("PASS custom key and saved or temporary session settings");
}
finally { if (Directory.Exists(settingsDirectory)) Directory.Delete(settingsDirectory, true); }

// The tests always run against the Debug server build, even when the tests themselves run
// in Release; building it is documented in AGENTS.md.
var serverDll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "TransferAssistant.Server", "bin", "Debug", "net8.0", "TransferAssistant.Server.dll"));
if (!File.Exists(serverDll)) throw new Exception($"The Debug server has not been built: {serverDll}");
var dotnetHost = ResolveDotnetHost();
var baseUrl = "http://127.0.0.1:5089/";
var temp = Path.Combine(Path.GetTempPath(), "transfer-assistant-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temp);
var storage = Path.Combine(temp, "storage");
var serverLog = new StringBuilder();
var serverLogGate = new object();
using var health = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(3) };
Process? server = null;
Process? restarted = null;
try
{
    EnsureTestPortIsFree();
    // Launch from outside the repository on purpose: the server must not depend on the cwd.
    server = StartServer(dotnetHost, serverDll, baseUrl, storage, temp, serverLog, serverLogGate);
    await WaitForHealthyAsync(health, () => server, serverLog, serverLogGate);
    Console.WriteLine("PASS server started and /healthz reported ok");

    using (var probe = await health.GetAsync("healthz"))
    {
        Check(probe.StatusCode == HttpStatusCode.OK, $"/healthz returned HTTP {(int)probe.StatusCode} without a key");
        using var document = JsonDocument.Parse(await probe.Content.ReadAsStringAsync());
        Check(document.RootElement.TryGetProperty("status", out var status) && status.GetString() == "ok", "/healthz did not report status ok");
    }
    using (var probe = await health.GetAsync("readyz"))
        Check(probe.StatusCode == HttpStatusCode.OK, $"/readyz returned HTTP {(int)probe.StatusCode} without a key");
    Console.WriteLine("PASS health and readiness probes are reachable without a key");

    using var raw = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(60) };
    await ExpectUnauthorizedAsync(raw, "api/items", null);
    await ExpectUnauthorizedAsync(raw, "api/items", new string('z', 64));
    await ExpectUnauthorizedAsync(raw, "api/items", new string('a', 63));
    Console.WriteLine("PASS /api requests without a valid key are rejected");

    var key = "云";
    using var sender = new RelayClient(baseUrl, key, "sender");
    using var receiver = new RelayClient(baseUrl, key, "receiver");
    using var stranger = new RelayClient(baseUrl, "a", "stranger");

    using var eventsStop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var eventCount = 0;
    var watching = receiver.WatchAsync(() =>
    {
        if (Interlocked.Increment(ref eventCount) >= 2) notified.TrySetResult();
        return Task.CompletedTask;
    }, eventsStop.Token);
    await Task.Delay(300);

    var originalText = "第一行\n第二行\r\n<br> & <script>\t末尾  ";
    var text = await sender.SendTextAsync(originalText);
    await notified.Task.WaitAsync(TimeSpan.FromSeconds(5));
    eventsStop.Cancel();
    await watching;
    Console.WriteLine("PASS server event push");
    Check((await receiver.GetItemsAsync()).Single().Text == originalText, "Text changed during transfer");
    Check((await stranger.GetItemsAsync()).Count == 0, "Another key can see this room");

    var source = Path.Combine(temp, "sample.bin");
    var target = Path.Combine(temp, "received.bin");
    var bytes = Enumerable.Range(0, 100_000).Select(i => (byte)(i * 71)).ToArray();
    await File.WriteAllBytesAsync(source, bytes);
    var file = await sender.SendFileAsync(source);
    Check(file.Status == "已传至服务器" && file.Transport == "中继", "Upload status is incorrect");
    await receiver.DownloadAsync(file.Id, target);
    Check(bytes.SequenceEqual(await File.ReadAllBytesAsync(target)), "Downloaded bytes differ");
    Check((await sender.GetItemsAsync()).Single(item => item.Id == file.Id).Status == "已接收", "Receive status is missing");
    Console.WriteLine("PASS relay text, binary file, key isolation, receive status");

    // Kestrel's default 30,000,000-byte body limit used to reject this before the handler ran.
    var largeBytes = CreateDeterministicBytes(32 * 1024 * 1024, 0x9E3779B9u);
    var largeHash = Convert.ToHexString(SHA256.HashData(largeBytes));
    var largeSource = Path.Combine(temp, "large-32-mib.bin");
    var largeTarget = Path.Combine(temp, "large-32-mib.received.bin");
    await File.WriteAllBytesAsync(largeSource, largeBytes);
    var large = await sender.SendFileAsync(largeSource);
    Check(large.Size == largeBytes.Length, "Large upload size is wrong");
    Check(string.Equals(large.Sha256, largeHash, StringComparison.OrdinalIgnoreCase), "Large upload SHA-256 is wrong");
    await receiver.DownloadAsync(large.Id, largeTarget);
    Check(new FileInfo(largeTarget).Length == largeBytes.Length, "Large download size is wrong");
    await using (var downloaded = File.OpenRead(largeTarget))
        Check(string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(downloaded)), largeHash, StringComparison.OrdinalIgnoreCase), "Large download SHA-256 is wrong");
    Check((await sender.GetItemsAsync()).Single(item => item.Id == large.Id).Status == "已接收", "Large file receive status is missing");
    Console.WriteLine("PASS 32 MiB relay upload and download with SHA-256");
    File.Delete(largeSource);
    File.Delete(largeTarget);

    // v2 protocol: gzip chunk transport, resumable status, complete, server-side dedup,
    // and a client download resumed from a stable .partial sidecar.
    var v2Key = TransferIdentity.GenerateKey();
    using var v2Http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(60) };
    v2Http.DefaultRequestHeaders.Add("X-Transfer-Key", TransferIdentity.KeyDigest(v2Key));
    v2Http.DefaultRequestHeaders.Add("X-Device-Id", "v2-sender");
    using (var capabilitiesResponse = await v2Http.GetAsync("api/v2/capabilities"))
    {
        capabilitiesResponse.EnsureSuccessStatusCode();
        var capabilities = await capabilitiesResponse.Content.ReadFromJsonAsync<ServerCapabilities>();
        Check(capabilities is { ApiVersion: 2, ChunkedUpload: true, Compression: true, Deduplication: true },
            "v2 capabilities do not advertise chunked upload, compression and deduplication");
    }

    var v2Bytes = CreateDeterministicBytes(9 * 1024 * 1024 + 123, 0x51ED270Bu);
    var v2Hash = Convert.ToHexString(SHA256.HashData(v2Bytes));
    using var v2Init = await v2Http.PostAsJsonAsync("api/v2/uploads",
        new UploadInitRequest("v2-source.bin", v2Bytes.Length, v2Hash));
    v2Init.EnsureSuccessStatusCode();
    var v2Session = await v2Init.Content.ReadFromJsonAsync<UploadSessionInfo>()
        ?? throw new Exception("v2 init returned no session");
    Check(v2Session.TotalChunks == 3 && v2Session.ChunkSize == 4 * 1024 * 1024,
        "v2 init returned an unexpected chunk layout");

    var firstChunk = v2Bytes[..v2Session.ChunkSize];
    var firstResult = await PutChunkAsync(v2Http, v2Session.UploadId, 0, firstChunk, compress: true);
    Check(!firstResult.AlreadyPresent, "First v2 chunk was unexpectedly idempotent");
    using (var statusResponse = await v2Http.GetAsync($"api/v2/uploads/{v2Session.UploadId}"))
    {
        statusResponse.EnsureSuccessStatusCode();
        var status = await statusResponse.Content.ReadFromJsonAsync<UploadSessionInfo>()
            ?? throw new Exception("v2 status returned no session");
        Check(status.UploadedChunks.Contains(0), "v2 status did not report the uploaded chunk");
    }
    for (var index = 1; index < v2Session.TotalChunks; index++)
    {
        var offset = index * v2Session.ChunkSize;
        var length = Math.Min(v2Session.ChunkSize, v2Bytes.Length - offset);
        await PutChunkAsync(v2Http, v2Session.UploadId, index, v2Bytes.AsSpan(offset, length).ToArray(), compress: index == 1);
    }
    var v2ItemId = Guid.Empty;
    using (var completeResponse = await v2Http.PostAsJsonAsync(
        $"api/v2/uploads/{v2Session.UploadId}/complete", new { }))
    {
        completeResponse.EnsureSuccessStatusCode();
        var completed = await completeResponse.Content.ReadFromJsonAsync<UploadCompleteResult>()
            ?? throw new Exception("v2 complete returned no item");
        v2ItemId = completed.Item.Id;
        Check(completed.Item.Size == v2Bytes.Length, "v2 completed file size is wrong");
        Check(completed.Item.Sender == "v2-sender", "v2 completed item lost its sender");
        Check(string.Equals(completed.Item.Sha256, v2Hash, StringComparison.OrdinalIgnoreCase),
            "v2 completed file hash is wrong");

        using var dedupResponse = await v2Http.PostAsJsonAsync("api/v2/uploads",
            new UploadInitRequest("v2-source.bin", v2Bytes.Length, v2Hash));
        dedupResponse.EnsureSuccessStatusCode();
        var dedup = await dedupResponse.Content.ReadFromJsonAsync<UploadSessionInfo>()
            ?? throw new Exception("v2 dedup returned no session");
        Check(dedup.Deduplicated && dedup.Item?.Id == completed.Item.Id,
            "v2 dedup did not return the existing item");
    }
    Console.WriteLine("PASS v2 gzip chunks, resume status, completion and server dedup");

    var v2Target = Path.Combine(temp, "v2-resume.received.bin");
    var v2Partial = v2Target + ".partial";
    var v2State = v2Partial + ".json";
    const int resumeOffset = 1024 * 1024;
    await File.WriteAllBytesAsync(v2Partial, v2Bytes[..resumeOffset]);
    await File.WriteAllTextAsync(v2State, JsonSerializer.Serialize(new
    {
        Id = v2ItemId,
        Sha256 = v2Hash,
        Size = v2Bytes.Length
    }));
    using (var v2Downloader = new RelayClient(baseUrl, v2Key, "v2-downloader"))
    {
        var v2Items = await v2Downloader.GetItemsAsync();
        var v2Item = v2Items.Single(item => item.Sha256 == v2Hash);
        await v2Downloader.DownloadAsync(v2Item.Id, v2Target, expectedSha256: v2Hash, expectedSize: v2Bytes.Length);
    }
    Check(v2Bytes.SequenceEqual(await File.ReadAllBytesAsync(v2Target)), "v2 resumed download bytes differ");
    Check(!File.Exists(v2Partial) && !File.Exists(v2State), "v2 resumed download left partial files");
    Console.WriteLine("PASS download resumes from .partial and verifies SHA-256");

    // A separate server exercises quota and TTL cleanup with small, fast settings.
    var limitedUrl = "http://127.0.0.1:5090/";
    var limitedStorage = Path.Combine(temp, "limited-storage");
    using var limitedHealth = new HttpClient { BaseAddress = new Uri(limitedUrl), Timeout = TimeSpan.FromSeconds(3) };
    Process? limited = null;
    try
    {
        EnsureTestPortIsFree(5090);
        limited = StartServer(dotnetHost, serverDll, limitedUrl, limitedStorage, temp, serverLog, serverLogGate,
            new Dictionary<string, string>
            {
                ["ROOM_QUOTA_BYTES"] = "1024",
                ["MIN_FREE_BYTES"] = "0",
                ["UPLOAD_TTL_SECONDS"] = "5",
                ["CLEANUP_INTERVAL_SECONDS"] = "5"
            });
        await WaitForHealthyAsync(limitedHealth, () => limited, serverLog, serverLogGate);
        using var limitedHttp = new HttpClient { BaseAddress = new Uri(limitedUrl), Timeout = TimeSpan.FromSeconds(10) };
        limitedHttp.DefaultRequestHeaders.Add("X-Transfer-Key", TransferIdentity.KeyDigest(TransferIdentity.GenerateKey()));
        limitedHttp.DefaultRequestHeaders.Add("X-Device-Id", "v2-limited");
        var tinyHash = Convert.ToHexString(SHA256.HashData(new byte[] { 1 }));
        using (var tinyResponse = await limitedHttp.PostAsJsonAsync("api/v2/uploads",
            new UploadInitRequest("tiny.bin", 1, tinyHash)))
        {
            tinyResponse.EnsureSuccessStatusCode();
            var tiny = await tinyResponse.Content.ReadFromJsonAsync<UploadSessionInfo>()
                ?? throw new Exception("limited init returned no session");
            await Task.Delay(TimeSpan.FromSeconds(11));
            using var expired = await limitedHttp.GetAsync($"api/v2/uploads/{tiny.UploadId}");
            Check((int)expired.StatusCode is 404 or 410, "Expired v2 session was still readable");
        }
        using (var quotaResponse = await limitedHttp.PostAsJsonAsync("api/v2/uploads",
            new UploadInitRequest("too-big.bin", 2048, new string('0', 64))))
            Check((int)quotaResponse.StatusCode == 507, $"Quota rejection returned HTTP {(int)quotaResponse.StatusCode} instead of 507");
        Console.WriteLine("PASS v2 quota and TTL cleanup");
    }
    finally
    {
        StopServer(ref limited);
        if (Directory.Exists(limitedStorage)) Directory.Delete(limitedStorage, true);
    }

    var oversizedKey = TransferIdentity.GenerateKey();
    using (var request = Authenticated(HttpMethod.Get, "api/items", oversizedKey))
    using (var response = await raw.SendAsync(request))
    {
        response.EnsureSuccessStatusCode();
        Check((await response.Content.ReadFromJsonAsync<List<TransferItem>>()) is { Count: 0 }, "Oversized text room was not empty before the test");
    }
    var oversizedPayload = JsonSerializer.Serialize(new TextRequest(new string('x', 1_000_001), "quality-negative"));
    using (var request = Authenticated(HttpMethod.Post, "api/text", oversizedKey))
    {
        request.Content = new StringContent(oversizedPayload, Encoding.UTF8, "application/json");
        using var response = await raw.SendAsync(request);
        Check((int)response.StatusCode is 400 or 413, $"Oversized text returned HTTP {(int)response.StatusCode} instead of 400/413");
    }
    using (var request = Authenticated(HttpMethod.Get, "api/items", oversizedKey))
    using (var response = await raw.SendAsync(request))
    {
        response.EnsureSuccessStatusCode();
        Check((await response.Content.ReadFromJsonAsync<List<TransferItem>>()) is { Count: 0 }, "Oversized text was recorded in the room");
    }
    Console.WriteLine("PASS text over 1,000,000 characters is rejected without a record");

    var hugeBodyKey = TransferIdentity.GenerateKey();
    var hugeBodyPayload = JsonSerializer.Serialize(new TextRequest(new string('x', 9 * 1024 * 1024), "quality-huge-body"));
    using (var request = Authenticated(HttpMethod.Post, "api/text", hugeBodyKey))
    {
        request.Content = new StringContent(hugeBodyPayload, Encoding.UTF8, "application/json");
        using var response = await raw.SendAsync(request);
        Check((int)response.StatusCode == 413, $"Huge text body returned HTTP {(int)response.StatusCode} instead of 413");
    }
    using (var request = Authenticated(HttpMethod.Get, "api/items", hugeBodyKey))
    using (var response = await raw.SendAsync(request))
    {
        response.EnsureSuccessStatusCode();
        Check((await response.Content.ReadFromJsonAsync<List<TransferItem>>()) is { Count: 0 }, "Huge text body was recorded in the room");
    }
    Console.WriteLine("PASS oversized text body is rejected before parsing");

    var hugeDirectKey = TransferIdentity.GenerateKey();
    var hugeDirectPayload = JsonSerializer.Serialize(new DirectFileRequest(
        Guid.NewGuid(), new string('x', 2 * 1024 * 1024), 1, new string('0', 64)));
    using (var request = Authenticated(HttpMethod.Post, "api/direct-files", hugeDirectKey))
    {
        request.Content = new StringContent(hugeDirectPayload, Encoding.UTF8, "application/json");
        using var response = await raw.SendAsync(request);
        Check((int)response.StatusCode == 413, $"Huge direct-file body returned HTTP {(int)response.StatusCode} instead of 413");
    }
    using (var request = Authenticated(HttpMethod.Get, "api/items", hugeDirectKey))
    using (var response = await raw.SendAsync(request))
    {
        response.EnsureSuccessStatusCode();
        Check((await response.Content.ReadFromJsonAsync<List<TransferItem>>()) is { Count: 0 }, "Huge direct-file body was recorded in the room");
    }
    Console.WriteLine("PASS oversized direct-file body is rejected before parsing");

    using var peerA = new LanPeerService(key, "peer-a");
    using var peerB = new LanPeerService(key, "peer-b");
    await Task.Delay(6000);
    Check(peerA.HasPeers && peerB.HasPeers, "LAN peers were not discovered");
    var directId = Guid.NewGuid();
    peerA.Share(directId, source);
    var direct = await sender.PublishDirectFileAsync(directId, source);
    var directTarget = Path.Combine(temp, "direct.bin");
    await peerB.DownloadAsync("peer-a", directId, directTarget, direct.Sha256);
    await receiver.MarkReceivedAsync(directId);
    Check(bytes.SequenceEqual(await File.ReadAllBytesAsync(directTarget)), "Direct bytes differ");
    Check((await sender.GetItemsAsync()).Single(item => item.Id == directId).Status == "已接收", "Direct receive status is missing");
    Console.WriteLine("PASS LAN discovery, direct file, checksum, receive status");

    try
    {
        await peerB.DownloadAsync("peer-a", directId, directTarget, new string('0', 64));
        throw new Exception("Corrupted checksum was accepted");
    }
    catch (InvalidDataException) { }
    Check(bytes.SequenceEqual(await File.ReadAllBytesAsync(directTarget)), "A failed download changed the existing file");
    Console.WriteLine("PASS checksum failure leaves target unchanged");

    // Create a room whose metadata is corrupted while the server is stopped. Restarting must
    // quarantine the file without crashing and start that room empty.
    var corruptKey = TransferIdentity.GenerateKey();
    var corruptRoomFile = Path.Combine(storage, TransferIdentity.RoomId(corruptKey) + ".json");
    using (var corruptSeed = new RelayClient(baseUrl, corruptKey, "corrupt-device"))
        await corruptSeed.SendTextAsync("损坏前的记录");
    Check(File.Exists(corruptRoomFile), "Corrupt-room fixture was not written");

    StopServer(ref server);
    File.WriteAllText(corruptRoomFile, "{ this is not valid json");
    restarted = StartServer(dotnetHost, serverDll, baseUrl, storage, temp, serverLog, serverLogGate);
    await WaitForHealthyAsync(health, () => restarted, serverLog, serverLogGate);

    var restored = await sender.GetItemsAsync();
    Check(restored.Any(item => item.Id == text.Id && item.Text == originalText), "Text history did not survive restart");
    Check(restored.Any(item => item.Id == file.Id && item.Status == "已接收"), "File status did not survive restart");
    Console.WriteLine("PASS server restart preserves history and status");

    using (var corrupted = new RelayClient(baseUrl, corruptKey, "corrupt-device"))
    {
        Check((await corrupted.GetItemsAsync()).Count == 0, "Corrupted room metadata did not recover as an empty room");
        Check(!File.Exists(corruptRoomFile), "Corrupted room metadata was not moved aside");
        var quarantined = Directory.GetFiles(storage, Path.GetFileName(corruptRoomFile) + ".corrupt-*");
        Check(quarantined.Length == 1, "Corrupted room metadata was not quarantined");
        Check(File.ReadAllText(quarantined[0]) == "{ this is not valid json", "Quarantined metadata did not preserve the original bytes");
        var recovered = await corrupted.SendTextAsync("恢复后写入");
        Check((await corrupted.GetItemsAsync()).Single(item => item.Id == recovered.Id).Text == "恢复后写入", "Corrupted room could not accept a new record");
    }
    Console.WriteLine("PASS corrupted room metadata quarantined and recovered");
}
finally
{
    StopServer(ref server);
    StopServer(ref restarted);
    if (Directory.Exists(temp)) Directory.Delete(temp, true);
}

static void EnsureTestPortIsFree(int port = 5089)
{
    try
    {
        using var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        listener.Stop();
    }
    catch (SocketException exception)
    {
        throw new Exception($"TCP port {port} is already in use; stop the other server before running the integration tests.", exception);
    }
}

static string ResolveDotnetHost()
{
    var processPath = Environment.ProcessPath;
    if (processPath is not null && Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        return processPath;
    var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
    if (!string.IsNullOrWhiteSpace(dotnetRoot))
    {
        var candidate = Path.Combine(dotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        if (File.Exists(candidate)) return candidate;
    }
    return "dotnet";
}

static Process StartServer(string dotnetHost, string serverDll, string baseUrl, string storage, string workingDirectory,
    StringBuilder log, object logGate, Dictionary<string, string>? extraEnvironment = null)
{
    var start = new ProcessStartInfo(dotnetHost)
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        WorkingDirectory = workingDirectory
    };
    start.ArgumentList.Add(serverDll);
    start.Environment["LISTEN_URL"] = baseUrl.TrimEnd('/');
    start.Environment["STORAGE_DIR"] = storage;
    start.Environment.Remove("TLS_CERT_PATH");
    if (extraEnvironment is not null)
    {
        foreach (var (key, value) in extraEnvironment) start.Environment[key] = value;
    }
    var process = new Process { StartInfo = start };
    process.OutputDataReceived += (_, args) => AppendServerLog(log, logGate, args.Data);
    process.ErrorDataReceived += (_, args) => AppendServerLog(log, logGate, args.Data);
    if (!process.Start()) throw new Exception("The server process could not be started.");
    process.BeginOutputReadLine();
    process.BeginErrorReadLine();
    return process;
}

static void AppendServerLog(StringBuilder log, object logGate, string? line)
{
    if (line is null) return;
    lock (logGate)
    {
        log.AppendLine(line);
        if (log.Length > 100_000) log.Remove(0, log.Length - 100_000);
    }
}

static string DescribeServerLog(StringBuilder log, object logGate)
{
    string text;
    lock (logGate) text = log.ToString();
    return text.Length == 0
        ? Environment.NewLine + "(no server output was captured)"
        : Environment.NewLine + "--- server output ---" + Environment.NewLine + text + "--- end server output ---";
}

static async Task WaitForHealthyAsync(HttpClient health, Func<Process?> process, StringBuilder log, object logGate)
{
    var timeout = TimeSpan.FromSeconds(20);
    using var deadline = new CancellationTokenSource(timeout);
    Exception? lastError = null;
    while (!deadline.IsCancellationRequested)
    {
        var serverProcess = process();
        if (serverProcess is { HasExited: true })
            throw new Exception($"The server exited with code {serverProcess.ExitCode} before becoming healthy.{DescribeServerLog(log, logGate)}");
        try
        {
            using var response = await health.GetAsync("healthz", deadline.Token);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                var body = await response.Content.ReadAsStringAsync(deadline.Token);
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.TryGetProperty("status", out var status) && status.GetString() == "ok") return;
                lastError = new Exception($"Unexpected /healthz payload: {body}");
            }
            else
            {
                lastError = new Exception($"/healthz returned HTTP {(int)response.StatusCode}.");
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { break; }
        catch (HttpRequestException exception) { lastError = exception; }
        catch (OperationCanceledException exception) { lastError = exception; }
        catch (JsonException exception) { lastError = exception; }
        try { await Task.Delay(TimeSpan.FromMilliseconds(200), deadline.Token); }
        catch (OperationCanceledException) { break; }
    }
    throw new Exception($"The server did not become healthy within {timeout.TotalSeconds:0} seconds (last error: {lastError?.Message}).{DescribeServerLog(log, logGate)}");
}

static async Task ExpectUnauthorizedAsync(HttpClient client, string path, string? rawKeyHeader)
{
    using var request = new HttpRequestMessage(HttpMethod.Get, path);
    if (rawKeyHeader is not null) request.Headers.Add("X-Transfer-Key", rawKeyHeader);
    using var response = await client.SendAsync(request);
    Check((int)response.StatusCode == 401, $"{path} without a valid key returned HTTP {(int)response.StatusCode} instead of 401.");
}

static HttpRequestMessage Authenticated(HttpMethod method, string path, string key, string device = "quality-negative")
{
    var request = new HttpRequestMessage(method, path);
    request.Headers.Add("X-Transfer-Key", TransferIdentity.KeyDigest(key));
    request.Headers.Add("X-Device-Id", device);
    return request;
}

static byte[] CreateDeterministicBytes(int length, uint seed)
{
    var data = new byte[length];
    var state = seed;
    for (var index = 0; index < data.Length; index++)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        data[index] = (byte)(state >> 24);
    }
    return data;
}

static async Task<UploadChunkResult> PutChunkAsync(HttpClient http, Guid uploadId, int index, byte[] raw, bool compress)
{
    var body = raw;
    if (compress)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(raw);
        body = output.ToArray();
    }
    using var request = new HttpRequestMessage(HttpMethod.Put, $"api/v2/uploads/{uploadId}/chunks/{index}");
    var content = new ByteArrayContent(body);
    content.Headers.ContentType = new("application/octet-stream");
    content.Headers.Add("X-Chunk-Sha256", Convert.ToHexString(SHA256.HashData(raw)));
    if (compress) content.Headers.ContentEncoding.Add("gzip");
    request.Content = content;
    using var response = await http.SendAsync(request);
    if (!response.IsSuccessStatusCode)
        throw new Exception($"v2 chunk {index} returned HTTP {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    return await response.Content.ReadFromJsonAsync<UploadChunkResult>()
        ?? throw new Exception($"v2 chunk {index} returned no result");
}

static void StopServer(ref Process? process)
{
    if (process is null) return;
    var current = process;
    process = null;
    try
    {
        if (!current.HasExited) current.Kill(true);
        current.WaitForExit();
    }
    catch (InvalidOperationException) { }
    finally { current.Dispose(); }
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
