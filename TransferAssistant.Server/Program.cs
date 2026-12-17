using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using HttpProtocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols;
using TransferAssistant.Server;

var serverRoot = AppContext.BaseDirectory;
var reset = args.Contains("--set-password");
var lan = args.Contains("--lan");
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args.Where(a => a is not ("--set-password" or "--lan")).ToArray(),
    ContentRootPath = serverRoot
});
var config = builder.Configuration;
var storage = Path.GetFullPath(Path.Combine(config["STORAGE_DIR"] ?? Path.Combine(serverRoot, "storage"), "drive"));
Directory.CreateDirectory(storage);
// A single writer owns the index and credentials, including during a password reset.
using var instance = new FileStream(Path.Combine(storage, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
var password = PasswordFile.Open(storage, reset);
if (reset) return;

var maximumFileBytes = config.GetValue("MAX_FILE_BYTES", 2_147_483_648L);
var quota = config.GetValue("ROOM_QUOTA_BYTES", 10L * 1024 * 1024 * 1024);
var freeSpace = config.GetValue("MIN_FREE_BYTES", 1L * 1024 * 1024 * 1024);
if (maximumFileBytes <= 0 || quota <= 0 || freeSpace < 0)
    throw new InvalidOperationException("请检查文件大小、容量和预留空间设置。");
var ttl = TimeSpan.FromSeconds(Math.Max(5, config.GetValue("UPLOAD_TTL_SECONDS", 86400)));
var cleanup = TimeSpan.FromSeconds(Math.Max(5, config.GetValue("CLEANUP_INTERVAL_SECONDS", 300)));
var certificate = config["TLS_CERT_PATH"];
var http3 = !string.IsNullOrEmpty(certificate) && config["ENABLE_HTTP3"]?.ToLowerInvariant() is "1" or "true" or "yes";
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(server =>
{
    server.Limits.MaxRequestBodySize = maximumFileBytes;
    if (!string.IsNullOrEmpty(certificate))
    {
        server.ListenAnyIP(5077, endpoint =>
        {
            endpoint.UseHttps(certificate, config["TLS_CERT_PASSWORD"]);
            if (http3) endpoint.Protocols = HttpProtocols.Http1AndHttp2AndHttp3;
        });
    }
});
if (string.IsNullOrEmpty(certificate))
{
    var urls = config["LISTEN_URL"]?.Split(';', StringSplitOptions.RemoveEmptyEntries)
        ?? (lan ? LanUrls() : ["http://127.0.0.1:5077"]);
    builder.WebHost.UseUrls(urls);
    if (lan && config["LISTEN_URL"] is null)
    {
        Console.WriteLine("本机访问 " + urls[0]);
        foreach (var url in urls.Skip(1)) Console.WriteLine("同一局域网的设备可访问 " + url);
        if (urls.Length == 1) Console.WriteLine("未检测到局域网 IPv4 地址，请连接网络后重新启动。");
        Console.WriteLine("HTTP 仅适用于可信局域网。请保持此窗口打开，按 Ctrl+C 停止。");
    }
}

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
});

var app = builder.Build();
using var sessions = new Sessions();
var drive = new DriveStore(storage, quota);
var uploads = new UploadManager(storage, maximumFileBytes, quota, freeSpace, ttl, app.Logger);
using var loginSlots = new SemaphoreSlim(3);

app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers.CacheControl = "no-store";
    headers.XContentTypeOptions = "nosniff";
    headers.ContentSecurityPolicy = "default-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'";
    headers["Referrer-Policy"] = "no-referrer";
    headers["Cross-Origin-Resource-Policy"] = "same-origin";
    try
    {
        await next();
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
    catch (Exception error) when (!context.Response.HasStarted)
    {
        var (status, message) = error switch
        {
            DriveException driveError => (driveError.StatusCode, driveError.Message),
            BadHttpRequestException { StatusCode: 413 } => (413, "请求内容过大。"),
            BadHttpRequestException or JsonException => (400, "请求格式有误。"),
            _ => (500, "操作失败，请检查服务器存储和日志。")
        };
        if (status == 500) app.Logger.LogError(error, "Drive request failed");
        await Error(status, message).ExecuteAsync(context);
    }
});

// Only the bundled assets are public, even if an operator places STORAGE_DIR under wwwroot.
var assets = new Dictionary<string, string>
{
    ["/"] = "index.html", ["/index.html"] = "index.html", ["/style.css"] = "style.css",
    ["/app.js"] = "app.js", ["/coast.svg"] = "coast.svg", ["/logo.svg"] = "logo.svg"
};
var types = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
foreach (var (url, name) in assets)
{
    var path = Path.Combine(serverRoot, "wwwroot", name);
    if (!File.Exists(path) || !types.TryGetContentType(name, out var contentType))
        throw new FileNotFoundException("缺少网页资源", path);
    app.MapGet(url, () => Results.File(path, contentType));
}

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
app.MapGet("/readyz", () =>
{
    try
    {
        var probe = Path.Combine(storage, ".ready-" + Guid.NewGuid().ToString("N"));
        using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        stream.WriteByte(0);
        return Results.Ok(new { status = "ready" });
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        return Results.StatusCode(503);
    }
});

app.UseRouting();
app.UseRateLimiter();
app.Use(async (context, next) =>
{
    var request = context.Request;
    if (context.GetEndpoint()?.Metadata.GetMetadata<DriveRoute>() is not { } route)
    {
        await next();
        return;
    }

    if (route.Private && !sessions.Authenticate(context, out _) &&
        !(route.FileRead && sessions.CanReadFile(request)))
    {
        await Error(401, "请重新登录。").ExecuteAsync(context);
        return;
    }
    // A cross-origin form cannot send this header and the server never enables CORS.
    if (!HttpMethods.IsGet(request.Method) && (request.Headers["X-Drive"] != "1" ||
        request.Headers["Sec-Fetch-Site"] == "cross-site"))
    {
        await Error(403, "请从网盘页面操作。").ExecuteAsync(context);
        return;
    }
    if (request.ContentLength > route.Limit)
    {
        await Error(413, "请求内容过大。").ExecuteAsync(context);
        return;
    }
    if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
        feature.MaxRequestBodySize = route.Limit;
    await next();
});

var api = app.MapGroup("/api").WithMetadata(new DriveRoute());
api.MapPost("/login", async (HttpContext context) =>
{
    var body = await Json<LoginRequest>(context);
    if (!loginSlots.Wait(0)) return Error(429, "登录请求过多，请稍后重试。");
    try
    {
        if (!password.Verify(body.Password)) return Error(401, "密码错误，请重新输入。");
        return sessions.Login(context, body.Remember);
    }
    finally { loginSlots.Release(); }
}).WithMetadata(new DriveRoute(4096, Private: false)).RequireRateLimiting("login");

api.MapPost("/logout", (HttpContext context) =>
{
    sessions.Logout(context);
    return Results.NoContent();
});
api.MapGet("/items", () => drive.Snapshot(maximumFileBytes));
api.MapPost("/items/move", async (HttpContext context) =>
{
    var body = await Json<MoveRequest>(context);
    drive.Move(body.Ids, body.ParentId);
    return Results.NoContent();
}).WithMetadata(new DriveRoute(1024 * 1024));
api.MapDelete("/items/{id:guid}", (Guid id) =>
    drive.Delete(id) ? Results.NoContent() : Results.NotFound());
api.MapPost("/folders", async (HttpContext context) =>
{
    var body = await Json<CreateFolderRequest>(context);
    return Results.Ok(drive.CreateFolder(body.Name, body.ParentId, Sender(context)));
});
api.MapPatch("/folders/{id:guid}", async (HttpContext context, Guid id) =>
{
    var body = await Json<RenameRequest>(context);
    return drive.Rename(id, "folder", body.Name) ? Results.NoContent() : Results.NotFound();
});
api.MapPatch("/files/{id:guid}", async (HttpContext context, Guid id) =>
{
    var body = await Json<RenameRequest>(context);
    return drive.Rename(id, "file", body.Name) ? Results.NoContent() : Results.NotFound();
});
api.MapGet("/events", async (HttpContext context) =>
{
    if (sessions.Authenticate(context, out var expiry)) await drive.WatchAsync(context, expiry);
    else context.Response.StatusCode = 401;
});

api.MapPost("/text", async (HttpContext context) =>
{
    var body = await Json<TextRequest>(context);
    if (string.IsNullOrEmpty(body.Text) || body.Text.Length > 1_000_000)
        return Error(400, "请发送 1～1,000,000 个字符。");
    using var stream = new MemoryStream(Encoding.UTF8.GetBytes(body.Text));
    return Results.Ok(await uploads.StoreAsync(drive, stream, stream.Length, Sender(context), null, body.Text, context.RequestAborted));
}).WithMetadata(new DriveRoute(8 * 1024 * 1024));
api.MapGet("/text/{id:guid}", (Guid id) => drive.Read(id, "text"));
api.MapPost("/files", async (HttpContext context, Guid? parentId) =>
{
    var name = context.Request.Query["name"].ToString();
    if (!DriveStore.ValidName(name)) return Error(400, "文件名无效，请检查名称和长度。");
    if (context.Request.ContentLength is not long size) return Error(411, "上传需要指定文件大小。");
    return Results.Ok(await uploads.StoreAsync(drive, context.Request.Body, size,
        Sender(context), name, null, context.RequestAborted, parentId));
}).WithMetadata(new DriveRoute(maximumFileBytes));
api.MapPost("/files/{id:guid}/ticket", (HttpContext context, Guid id, bool? preview) =>
    sessions.FileTicket(context, id, preview == true));
api.MapGet("/files/{id:guid}", (Guid id) => drive.Read(id, "file")).WithMetadata(new DriveRoute(FileRead: true));
api.MapGet("/files/{id:guid}/preview", (Guid id) => drive.Read(id, "file", preview: true))
    .WithMetadata(new DriveRoute(FileRead: true));

api.MapGet("/v2/capabilities", () => new ServerCapabilities(
    2, true, true, true, http3, maximumFileBytes, UploadManager.ChunkSize, quota));
api.MapPost("/v2/uploads", async Task<UploadSessionInfo> (HttpContext context) =>
    uploads.Init(drive, await Json<UploadInitRequest>(context), Sender(context)));
api.MapGet("/v2/uploads/{id:guid}", (Guid id) => uploads.Get(id));
api.MapPut("/v2/uploads/{id:guid}/chunks/{index:int}", (HttpContext context, Guid id, int index) =>
    uploads.PutChunkAsync(id, index, context, context.RequestAborted))
    .WithMetadata(new DriveRoute(UploadManager.ChunkSize * 2));
api.MapPost("/v2/uploads/{id:guid}/complete", (Guid id) => uploads.CompleteAsync(drive, id));
api.MapDelete("/v2/uploads/{id:guid}", (Guid id) => uploads.Cancel(id) ? Results.NoContent() : Results.NotFound());

var stopping = app.Lifetime.ApplicationStopping;
_ = Task.Run(async () =>
{
    using var timer = new PeriodicTimer(cleanup);
    try
    {
        while (await timer.WaitForNextTickAsync(stopping)) uploads.CleanupExpired();
    }
    catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
});
app.Run();

static string[] LanUrls()
{
    var addresses = NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Select(a => a.Address)
        .Where(ip => ip.GetAddressBytes() is [10, _, _, _] or [192, 168, _, _] or [172, >= 16 and <= 31, _, _]);
    return addresses.Prepend(IPAddress.Loopback).Distinct().Select(ip => $"http://{ip}:5077").ToArray();
}

static string Sender(HttpContext context) =>
    context.Request.Headers["X-Device-Id"].ToString() is { Length: > 0 and <= 128 } sender ? sender : "web";

static IResult Error(int status, string error) => Results.Json(new { error }, statusCode: status);

static async Task<T> Json<T>(HttpContext context) where T : class
{
    if (!context.Request.HasJsonContentType()) throw new BadHttpRequestException("JSON required.");
    return await context.Request.ReadFromJsonAsync<T>(context.RequestAborted) ?? throw new JsonException();
}

internal sealed record DriveRoute(long Limit = 8192, bool Private = true, bool FileRead = false);
internal sealed record LoginRequest(string Password, bool Remember = false);
internal sealed record TextRequest(string Text);
internal sealed record RenameRequest(string Name);
internal sealed record CreateFolderRequest(string Name, Guid? ParentId);
internal sealed record MoveRequest(Guid[] Ids, [property: System.Text.Json.Serialization.JsonRequired] Guid? ParentId);
