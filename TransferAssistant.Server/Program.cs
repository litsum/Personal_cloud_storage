using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using TransferAssistant.Core;
using TransferAssistant.Server;

const int MaximumTextLength = 1_000_000;

// The server may be launched from any working directory (for example as a child process
// from the repository root), so resolve content and web root from the application directory.
var serverRoot = AppContext.BaseDirectory;
var webRoot = Path.Combine(serverRoot, "wwwroot");
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = serverRoot
});

var maximumFileBytes = builder.Configuration.GetValue("MAX_FILE_BYTES", 2_147_483_648L);
var roomQuotaBytes = builder.Configuration.GetValue("ROOM_QUOTA_BYTES", 20L * 1024 * 1024 * 1024);
var minimumFreeBytes = builder.Configuration.GetValue("MIN_FREE_BYTES", 1L * 1024 * 1024 * 1024);
var uploadTtl = TimeSpan.FromSeconds(Math.Max(5, builder.Configuration.GetValue("UPLOAD_TTL_SECONDS", 86_400)));
var cleanupInterval = TimeSpan.FromSeconds(Math.Max(5, builder.Configuration.GetValue("CLEANUP_INTERVAL_SECONDS", 300)));
var http3Setting = builder.Configuration["ENABLE_HTTP3"];
var enableHttp3 = string.Equals(http3Setting, "1", StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(http3Setting, "true", StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(http3Setting, "yes", StringComparison.OrdinalIgnoreCase);
var certificatePath = builder.Configuration["TLS_CERT_PATH"];
// HTTP/3 is opt-in: it requires TLS, a QUIC-capable platform and a UDP path. Keeping it
// explicit avoids taking an otherwise healthy HTTP/1.1+2 deployment down on a host without
// MsQuic support.
var http3Active = enableHttp3 && certificatePath is { Length: > 0 };

// The default host registers the Windows EventLog provider, which crashes startup when the
// current account cannot open the ".NET Runtime" source. Register console logging only; log
// levels remain configurable through Logging__LogLevel__* and Logging__Console__*.
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

builder.WebHost.ConfigureKestrel(options =>
{
    // Kestrel's default MaxRequestBodySize is 30,000,000 bytes and would reject valid relay
    // uploads between 30 MB and the configured relay limit before the handler can see them.
    options.Limits.MaxRequestBodySize = maximumFileBytes;
    if (certificatePath is { Length: > 0 })
    {
        options.ListenAnyIP(5077, endpoint =>
        {
            endpoint.UseHttps(certificatePath);
            if (http3Active) endpoint.Protocols = HttpProtocols.Http1AndHttp2AndHttp3;
        });
    }
});
if (certificatePath is not { Length: > 0 })
    builder.WebHost.UseUrls(builder.Configuration["LISTEN_URL"] ?? "http://127.0.0.1:5077");

var app = builder.Build();
var processStarted = Environment.TickCount64;
var rooms = new ConcurrentDictionary<string, Room>();
var storage = builder.Configuration["STORAGE_DIR"] ?? Path.Combine(serverRoot, "storage");
Directory.CreateDirectory(storage);
var uploads = new UploadManager(storage, maximumFileBytes, roomQuotaBytes, minimumFreeBytes, uploadTtl, app.Logger);
var serviceName = "TransferAssistant.Server";
var version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "unknown";

// Unhandled errors become JSON without stack traces; request body limit violations keep 413.
app.UseExceptionHandler(exceptionApp => exceptionApp.Run(async context =>
{
    var error = context.Features.Get<IExceptionHandlerFeature>()?.Error;
    var status = error is Microsoft.AspNetCore.Http.BadHttpRequestException badRequest && badRequest.StatusCode is >= 400 and <= 599
        ? badRequest.StatusCode
        : StatusCodes.Status500InternalServerError;
    if (status == StatusCodes.Status500InternalServerError)
        app.Logger.LogError(error, "Unhandled server error");
    else
        app.Logger.LogWarning("Request rejected with {StatusCode}: {Message}", status, error?.Message);
    if (context.Response.HasStarted) return;
    context.Response.Clear();
    context.Response.StatusCode = status;
    await context.Response.WriteAsJsonAsync(new
    {
        error = status == StatusCodes.Status413PayloadTooLarge
            ? "Request body exceeds the maximum allowed size."
            : "The server could not process the request.",
        traceId = Activity.Current?.Id ?? context.TraceIdentifier
    }, context.RequestAborted);
}));

// The fallback web UI is optional: serve it only when wwwroot was copied next to the server.
if (Directory.Exists(webRoot))
{
    app.UseDefaultFiles();
    app.UseStaticFiles();
}
else
{
    app.Logger.LogWarning("Web UI directory {WebRoot} was not found; the static fallback UI is disabled.", webRoot);
}

app.Use(async (context, next) =>
{
    // Health probes are intentionally reachable without a transfer key.
    if (context.Request.Path.StartsWithSegments("/healthz") || context.Request.Path.StartsWithSegments("/readyz"))
    {
        await next();
        return;
    }
    var digest = context.Request.Headers["X-Transfer-Key"].ToString();
    if (digest.Length != 64 || !digest.All(Uri.IsHexDigit))
    {
        await WriteJsonError(context, StatusCodes.Status401Unauthorized,
            "A valid 64-character hex X-Transfer-Key header is required.");
        return;
    }
    var roomId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("room:" + digest.ToUpperInvariant())));
    context.Items["room"] = rooms.GetOrAdd(roomId, id => new Room(Path.Combine(storage, id + ".json"), storage, app.Logger, roomQuotaBytes));
    await next();
});

app.MapGet("/healthz", () => Results.Json(new
{
    status = "ok",
    service = serviceName,
    version,
    uptimeSeconds = (Environment.TickCount64 - processStarted) / 1000
}));

app.MapGet("/readyz", () =>
{
    var storageReady = ProbeStorage(storage);
    return Results.Json(new
    {
        status = storageReady ? "ready" : "degraded",
        service = serviceName,
        version,
        storage = storageReady
    }, statusCode: storageReady ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
});

app.MapGet("/api/items", (HttpContext context) => ((Room)context.Items["room"]!).Snapshot());

app.MapGet("/api/v2/capabilities", () => Results.Json(new ServerCapabilities(
    2, true, true, true, http3Active, maximumFileBytes, UploadManager.ChunkSize, roomQuotaBytes)));

app.MapPost("/api/v2/uploads", async (HttpContext context) =>
{
    var request = await ReadJsonAsync<UploadInitRequest>(context);
    if (request is null)
        return JsonError(context, StatusCodes.Status400BadRequest, "A valid upload request is required.");
    try
    {
        var sender = context.Request.Headers["X-Device-Id"].ToString();
        return Results.Json(uploads.Init((Room)context.Items["room"]!, request, sender));
    }
    catch (UploadException exception)
    {
        return JsonError(context, exception.StatusCode, exception.Message);
    }
});

app.MapGet("/api/v2/uploads/{id:guid}", (HttpContext context, Guid id) =>
{
    try
    {
        return Results.Json(uploads.Get((Room)context.Items["room"]!, id));
    }
    catch (UploadException exception)
    {
        return JsonError(context, exception.StatusCode, exception.Message);
    }
});

app.MapPut("/api/v2/uploads/{id:guid}/chunks/{index:int}", async (HttpContext context, Guid id, int index) =>
{
    try
    {
        var result = await uploads.PutChunkAsync((Room)context.Items["room"]!, id, index, context, context.RequestAborted);
        return Results.Json(result);
    }
    catch (UploadException exception)
    {
        return JsonError(context, exception.StatusCode, exception.Message);
    }
});

app.MapPost("/api/v2/uploads/{id:guid}/complete", async (HttpContext context, Guid id) =>
{
    try
    {
        return Results.Json(await uploads.CompleteAsync((Room)context.Items["room"]!, id));
    }
    catch (UploadException exception)
    {
        return JsonError(context, exception.StatusCode, exception.Message);
    }
});

app.MapDelete("/api/v2/uploads/{id:guid}", (HttpContext context, Guid id) =>
    uploads.Cancel((Room)context.Items["room"]!, id) ? Results.NoContent() : Results.NotFound());

app.MapGet("/api/events", async (HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-cache";
    context.Response.Headers.Connection = "keep-alive";
    context.Response.ContentType = "text/event-stream";
    var room = (Room)context.Items["room"]!;
    using var subscription = room.Subscribe();
    await context.Response.WriteAsync("data: ready\n\n", context.RequestAborted);
    await context.Response.Body.FlushAsync(context.RequestAborted);
    await foreach (var _ in subscription.Reader.ReadAllAsync(context.RequestAborted))
    {
        await context.Response.WriteAsync("data: changed\n\n", context.RequestAborted);
        await context.Response.Body.FlushAsync(context.RequestAborted);
    }
});

app.MapPost("/api/text", async (HttpContext context) =>
{
    var request = await ReadJsonAsync<TextRequest>(context);
    if (request is null || string.IsNullOrEmpty(request.Text) || request.Text.Length > MaximumTextLength)
        return JsonError(context, StatusCodes.Status400BadRequest, "Text must contain 1 to 1,000,000 characters.");
    var item = new TransferItem(Guid.NewGuid(), "text", context.Request.Headers["X-Device-Id"].ToString(),
        request.Text, null, Encoding.UTF8.GetByteCount(request.Text), DateTimeOffset.UtcNow, "已传至服务器", "中继");
    if (!((Room)context.Items["room"]!).TryAdd(item))
        return JsonError(context, StatusCodes.Status507InsufficientStorage, "The room quota would be exceeded.");
    return Results.Ok(item);
});

app.MapPost("/api/files", async (HttpContext context) =>
{
    var name = Path.GetFileName(context.Request.Query["name"].ToString());
    if (string.IsNullOrWhiteSpace(name))
        return JsonError(context, StatusCodes.Status400BadRequest, "A non-empty file name query parameter is required.");
    if (context.Request.ContentLength is null)
        return JsonError(context, StatusCodes.Status400BadRequest, "A Content-Length header is required.");
    // Handler-side guard: Kestrel already rejects bodies above the limit, but the relay limit
    // must also hold when a proxy or a different host limit lets the request through.
    if (context.Request.ContentLength is long contentLength && contentLength > maximumFileBytes)
        return JsonError(context, StatusCodes.Status413PayloadTooLarge, "The file exceeds the configured relay limit.");
    var room = (Room)context.Items["room"]!;
    var id = Guid.NewGuid();
    var path = Path.Combine(storage, id.ToString("N"));
    try
    {
        long length = 0;
        var tooLarge = false;
        string hash;
        await using (var file = File.Create(path))
        using (var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var buffer = new byte[65536];
            int count;
            while ((count = await context.Request.Body.ReadAsync(buffer)) != 0)
            {
                if (length + count > maximumFileBytes) { tooLarge = true; break; }
                await file.WriteAsync(buffer.AsMemory(0, count));
                digest.AppendData(buffer, 0, count);
                length += count;
            }
            hash = Convert.ToHexString(digest.GetHashAndReset());
        }
        if (tooLarge) { File.Delete(path); return JsonError(context, StatusCodes.Status413PayloadTooLarge, "The file exceeds the configured relay limit."); }
        var item = new TransferItem(id, "file", context.Request.Headers["X-Device-Id"].ToString(),
            null, name, length, DateTimeOffset.UtcNow, "已传至服务器", "中继", hash);
        if (!room.TryAdd(item))
        {
            File.Delete(path);
            return JsonError(context, StatusCodes.Status507InsufficientStorage, "The room quota would be exceeded.");
        }
        return Results.Ok(item);
    }
    catch
    {
        File.Delete(path);
        throw;
    }
});

app.MapPost("/api/direct-files", async (HttpContext context) =>
{
    var request = await ReadJsonAsync<DirectFileRequest>(context);
    if (request is null || request.Id == Guid.Empty || string.IsNullOrWhiteSpace(request.FileName) ||
        request.Size < 0 || request.Sha256 is not { Length: 64 } || !request.Sha256.All(Uri.IsHexDigit))
        return JsonError(context, StatusCodes.Status400BadRequest, "Invalid direct file metadata.");
    var item = new TransferItem(request.Id, "file", context.Request.Headers["X-Device-Id"].ToString(),
        null, Path.GetFileName(request.FileName), request.Size, DateTimeOffset.UtcNow, "等待接收", "局域网直连", request.Sha256);
    if (!((Room)context.Items["room"]!).TryAdd(item))
        return JsonError(context, StatusCodes.Status507InsufficientStorage, "The room is at capacity.");
    return Results.Ok(item);
});

app.MapGet("/api/files/{id:guid}", (HttpContext context, Guid id) =>
{
    var room = (Room)context.Items["room"]!;
    if (room.Find(id) is not { Kind: "file" } item) return Results.NotFound();
    var path = Path.Combine(storage, id.ToString("N"));
    return File.Exists(path) ? Results.File(path, "application/octet-stream", item.FileName, enableRangeProcessing: true) : Results.NotFound();
});

app.MapPost("/api/items/{id:guid}/received", (HttpContext context, Guid id) =>
    ((Room)context.Items["room"]!).MarkReceived(id) ? Results.Ok() : Results.NotFound());

// JSON endpoints and upload chunks get narrower caps than the relay-wide limit. The chunk
// endpoint additionally accepts gzip, so its compressed body may exceed the raw chunk size.
app.Use(async (context, next) =>
{
    long limit = 0;
    if (context.Request.Path == "/api/text") limit = 8L * 1024 * 1024;
    else if (context.Request.Path == "/api/direct-files") limit = 1L * 1024 * 1024;
    else if (context.Request.Path.StartsWithSegments("/api/v2/uploads") &&
             context.Request.Path.Value?.Contains("/chunks/", StringComparison.Ordinal) == true)
        limit = UploadManager.ChunkSize * 2L;
    else if (context.Request.Path.StartsWithSegments("/api/v2/uploads"))
        limit = 1L * 1024 * 1024;
    if (limit > 0)
    {
        if (context.Request.ContentLength is long contentLength && contentLength > limit)
        {
            await WriteJsonError(context, StatusCodes.Status413PayloadTooLarge,
                "The request body is too large for this endpoint.");
            return;
        }
        var sizeFeature = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is { IsReadOnly: false }) sizeFeature.MaxRequestBodySize = limit;
    }
    await next();
});

// Expired upload sessions are removed without keeping a room or request alive. The same
// timer is deliberately simple: it runs on the host lifetime and logs only when it removes
// something, so an idle server stays quiet.
using var cleanupStop = new CancellationTokenSource();
_ = Task.Run(async () =>
{
    using var timer = new PeriodicTimer(cleanupInterval);
    try
    {
        while (await timer.WaitForNextTickAsync(cleanupStop.Token))
        {
            var removed = uploads.CleanupExpired();
            if (removed > 0) app.Logger.LogInformation("Removed {Count} expired upload sessions.", removed);
        }
    }
    catch (OperationCanceledException) when (cleanupStop.IsCancellationRequested) { }
});
app.Lifetime.ApplicationStopping.Register(cleanupStop.Cancel);

app.Run();

static async Task<T?> ReadJsonAsync<T>(HttpContext context)
{
    try
    {
        return await context.Request.ReadFromJsonAsync<T>(context.RequestAborted);
    }
    catch (JsonException)
    {
        // Malformed payloads are a client error, not an unhandled server error.
        return default;
    }
}

static IResult JsonError(HttpContext context, int statusCode, string message) =>
    Results.Json(new
    {
        error = message,
        traceId = Activity.Current?.Id ?? context.TraceIdentifier
    }, statusCode: statusCode);

static async Task WriteJsonError(HttpContext context, int statusCode, string message)
{
    if (context.Response.HasStarted) return;
    context.Response.StatusCode = statusCode;
    await context.Response.WriteAsJsonAsync(new
    {
        error = message,
        traceId = Activity.Current?.Id ?? context.TraceIdentifier
    }, context.RequestAborted);
}

static bool ProbeStorage(string directory)
{
    try
    {
        Directory.CreateDirectory(directory);
        var probe = Path.Combine(directory, ".ready-" + Guid.NewGuid().ToString("N"));
        using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        stream.WriteByte(0);
        return true;
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
        return false;
    }
}

sealed class Room
{
    private readonly List<TransferItem> _items = [];
    private readonly object _gate = new();
    private readonly string _path;
    private readonly string _storage;
    private readonly ILogger _logger;
    private readonly long _quotaBytes;
    private readonly Dictionary<Guid, Channel<string>> _subscribers = [];
    private long _usedBytes;

    public Room(string path, string storage, ILogger logger, long quotaBytes)
    {
        _path = path;
        _storage = storage;
        _logger = logger;
        _quotaBytes = quotaBytes;
        Id = Path.GetFileNameWithoutExtension(path);
        Load();
    }

    public string Id { get; }
    public long UsedBytes { get { lock (_gate) return _usedBytes; } }

    public bool TryAdd(TransferItem item)
    {
        lock (_gate)
        {
            var size = StorageSize(item);
            if (_usedBytes + size > _quotaBytes) return false;
            _items.Insert(0, item);
            _usedBytes += size;
            if (_items.Count > 200)
            {
                foreach (var old in _items.Skip(200))
                {
                    _usedBytes -= StorageSize(old);
                    if (old.Kind == "file" && old.Transport == "中继")
                    {
                        try { File.Delete(Path.Combine(_storage, old.Id.ToString("N"))); }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                }
                _items.RemoveRange(200, _items.Count - 200);
                if (_usedBytes < 0) _usedBytes = 0;
            }
            Save();
            Notify();
            return true;
        }
    }

    public TransferItem? FindByHash(string sha256)
    {
        lock (_gate)
        {
            return _items.FirstOrDefault(item =>
                item.Kind == "file" &&
                item.Transport == "中继" &&
                string.Equals(item.Sha256, sha256, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(Path.Combine(_storage, item.Id.ToString("N"))));
        }
    }

    public TransferItem[] Snapshot()
    {
        lock (_gate) return _items.ToArray();
    }

    public TransferItem? Find(Guid id)
    {
        lock (_gate) return _items.FirstOrDefault(item => item.Id == id);
    }

    public bool MarkReceived(Guid id)
    {
        lock (_gate)
        {
            var index = _items.FindIndex(item => item.Id == id);
            if (index < 0) return false;
            _items[index] = _items[index] with { Status = "已接收" };
            Save();
            Notify();
            return true;
        }
    }

    public Subscription Subscribe()
    {
        lock (_gate)
        {
            var id = Guid.NewGuid();
            var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(16)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false
            });
            _subscribers[id] = channel;
            return new Subscription(channel.Reader, () => { lock (_gate) _subscribers.Remove(id); });
        }
    }

    private void Load()
    {
        if (!File.Exists(_path)) return;
        try
        {
            var items = JsonSerializer.Deserialize<List<TransferItem?>>(File.ReadAllText(_path)) ?? [];
            _items.AddRange(items.OfType<TransferItem>().Take(200));
            _usedBytes = _items.Sum(item => StorageSize(item));
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            // Corrupted metadata must never fail a request: quarantine it and start empty.
            _items.Clear();
            _usedBytes = 0;
            if (TryQuarantine(out var quarantineFile))
                _logger.LogWarning(exception,
                    "Room metadata {RoomFile} was unreadable; quarantined as {QuarantineFile} and started an empty room.",
                    Path.GetFileName(_path), quarantineFile);
            else
                _logger.LogWarning(exception,
                    "Room metadata {RoomFile} was unreadable and could not be quarantined; started an empty room.",
                    Path.GetFileName(_path));
        }
    }

    private long StorageSize(TransferItem item) =>
        item.Kind == "file" && item.Transport == "中继" && item.Size > 0 ? item.Size : 0;

    private bool TryQuarantine(out string quarantineFile)
    {
        quarantineFile = _path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'");
        if (File.Exists(quarantineFile)) quarantineFile += "-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            File.Move(_path, quarantineFile);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "Could not quarantine unreadable room metadata file.");
            return false;
        }
    }

    private void Notify()
    {
        foreach (var channel in _subscribers.Values) channel.Writer.TryWrite("changed");
    }

    private void Save()
    {
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(_items));
        File.Move(temporary, _path, true);
    }
}

sealed class Subscription(ChannelReader<string> reader, Action dispose) : IDisposable
{
    public ChannelReader<string> Reader => reader;
    public void Dispose() => dispose();
}
