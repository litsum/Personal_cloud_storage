using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
var server = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..",
    "TransferAssistant.Server", "bin", configuration, "net8.0", "TransferAssistant.Server.dll"));
var root = Path.Combine(AppContext.BaseDirectory, "test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var drive = Path.Combine(root, "drive");
var password = " 密码 " + Guid.NewGuid().ToString("N") + " ";
var legacy = Path.Combine(root, new string('A', 64) + ".json");
File.WriteAllText(legacy, "legacy");
Process? process = null;
try
{
    using var client = await Start(password);
    var url = client.BaseAddress!;
    using var stranger = Browser(url);
    Check((await client.GetStringAsync("/")).Contains("枫屿网盘"), "web root");
    foreach (var path in new[] { "healthz", "readyz", "app.js", "coast.svg", "style.css", "logo.svg" })
        await Status(await client.GetAsync(path), 200);
    await Status(await client.GetAsync("storage/drive/password.json"), 404);
    Check(!File.ReadAllText(Path.Combine(drive, "password.json")).Contains(password.Trim().Split(' ')[^1]), "plaintext password on disk");
    stranger.DefaultRequestHeaders.Add("X-Transfer-Key", new string('B', 64));
    foreach (var path in new[] { "items", "events", "v2/capabilities", "files/" + Guid.NewGuid() })
        await Status(await stranger.GetAsync("api/" + path), 401);
    await Status(await stranger.PostAsJsonAsync("api/text", new { text = "unauthorized" }), 401);
    await Status(await stranger.PostAsJsonAsync("api/folders", new { name = "unauthorized" }), 401);
    await Status(await stranger.PostAsJsonAsync("api/items/move", new { }), 401);
    await Status(await client.PostAsJsonAsync("api/login", new { password = password.Trim() }), 401);
    var session = await RememberLogin(client, password);
    client.DefaultRequestHeaders.Remove("X-Drive");
    await Status(await client.PostAsJsonAsync("api/text", new { text = "form" }), 403);
    await Status(await client.PostAsJsonAsync("api/folders", new { name = "form" }), 403);
    client.DefaultRequestHeaders.Add("X-Drive", "1");
    Console.WriteLine("PASS assets, probes, protected endpoints, password and request checks");

    using var receiver = Browser(url);
    using var temporary = await receiver.PostAsJsonAsync("api/login", new { password });
    Check(!temporary.Headers.Contains("Set-Cookie"), "default login wrote a cookie");
    var token = (await Json(temporary)).GetProperty("token").GetString()!;
    Check(token.Length == 64, "temporary session");
    await Status(await receiver.GetAsync("api/items"), 401);
    receiver.DefaultRequestHeaders.Authorization = new("Bearer", token);
    using (var wrongMode = Browser(url))
    {
        wrongMode.DefaultRequestHeaders.Add("Cookie", "drive_session=" + token);
        await Status(await wrongMode.GetAsync("api/items"), 401);
        wrongMode.DefaultRequestHeaders.Authorization = new("Bearer", session.Split('=')[1]);
        await Status(await wrongMode.GetAsync("api/items"), 401);
    }
    using (var switched = Browser(url))
    {
        var old = await RememberLogin(switched, password);
        using var replacementLogin = await switched.PostAsJsonAsync("api/login", new { password, remember = false });
        Check(ClearsCookie(replacementLogin), "old cookie retained");
        var newToken = (await Json(replacementLogin)).GetProperty("token").GetString();
        switched.DefaultRequestHeaders.Add("Cookie", old);
        await Status(await switched.GetAsync("api/items"), 401);
        switched.DefaultRequestHeaders.Authorization = new("Bearer", newToken);
        await Status(await switched.GetAsync("api/items"), 200);
        await Status(await switched.PostAsync("api/logout", null), 204);
    }
    Console.WriteLine("PASS opt-in cookies, temporary login, credential isolation and cookie removal");
    using var subscription = await receiver.GetStreamAsync("api/events");
    using var feed = new StreamReader(subscription);
    Check(await Line() == "data: ready" && await Line() == "", "SSE ready");
    var original = " \t中文 <br> <p>字面 HTML</p>\r\n换行\n" + new string('字', 302) + "🌊  ";
    var note = await Json(await client.PostAsJsonAsync("api/text", new { text = original }));
    var textId = note.GetProperty("id").GetGuid();
    Check(await Line() == "data: changed", "SSE notification");
    Check(note.GetProperty("truncated").GetBoolean(), "text preview");
    Check(await receiver.GetStringAsync("api/text/" + textId) == original, "text round trip");
    await Status(await stranger.GetAsync("api/text/" + textId), 401);
    await Status(await client.PostAsJsonAsync("api/text", new { text = "" }), 400);
    await Status(await client.PostAsJsonAsync("api/text", new { text = new string('a', 1_000_001) }), 400);
    Console.WriteLine("PASS event stream, exact UTF-8 text and size validation");

    var bytes = RandomNumberGenerator.GetBytes(32 * 1024 * 1024);
    var file = await Json(await client.PostAsync("api/files?name=" + Uri.EscapeDataString("日记 #1.bin"), new ByteArrayContent(bytes)));
    var fileId = file.GetProperty("id").GetGuid();
    var link = "api/files/" + fileId;
    Check(file.GetProperty("sha256").GetString() == Hash(bytes), "checksum");
    Check(bytes.SequenceEqual(await receiver.GetByteArrayAsync(link)), "large file round trip");
    using var partialRequest = new HttpRequestMessage(HttpMethod.Get, link);
    partialRequest.Headers.Range = new(235, 263);
    using var partial = await receiver.SendAsync(partialRequest);
    Check(partial.StatusCode == HttpStatusCode.PartialContent &&
          (await partial.Content.ReadAsByteArrayAsync()).SequenceEqual(bytes[235..264]), "range download");
    await Status(await stranger.GetAsync(link), 401);
    await Status(await stranger.PostAsync(link + "/ticket", null), 401);
    var fileUrl = (await Json(await receiver.PostAsync(link + "/ticket", null))).GetProperty("url").GetString()!;
    Check(!fileUrl.Contains(token), "session in download URL");
    var query = fileUrl[fileUrl.IndexOf('?')..];
    using var nativeRequest = new HttpRequestMessage(HttpMethod.Get, fileUrl);
    nativeRequest.Headers.Range = new(235, 263);
    using var native = await stranger.SendAsync(nativeRequest);
    Check(native.StatusCode == HttpStatusCode.PartialContent &&
          (await native.Content.ReadAsByteArrayAsync()).SequenceEqual(bytes[235..264]), "ticket range download");
    await Status(await stranger.GetAsync("api/items" + query), 401);
    await Status(await stranger.GetAsync("api/files/" + Guid.NewGuid() + query), 401);
    await Status(await stranger.GetAsync(link + "/preview" + query), 401);
    await Status(await stranger.PatchAsJsonAsync(fileUrl, new { name = "denied" }), 401);
    await Status(await stranger.DeleteAsync("api/items/" + fileId), 401);
    await Status(await client.GetAsync(link + "/preview"), 415);
    await Status(await client.PatchAsJsonAsync(link, new { name = "../file" }), 400);
    await Status(await client.PatchAsJsonAsync(link, new { name = "新名字.bin" }), 204);
    await Status(await client.PostAsync("api/files?name=over", new ByteArrayContent(new byte[bytes.Length+1])), 413);
    await Status(await client.PostAsync("api/files?name=full", new ByteArrayContent(new byte[7 * 1024 * 1024])), 507);
    await Status(await client.PostAsync("api/files?name=empty", new ByteArrayContent([])), 200);
    Console.WriteLine("PASS file bytes, hash, range, limits, rename, empty files and quota");

    async Task<Guid> Folder(string name, Guid? parentId = null)
    {
        var folder = await Json(await client.PostAsJsonAsync("api/folders", new { name, parentId }));
        Check(folder.GetProperty("kind").GetString() == "folder" && folder.GetProperty("size").GetInt64() == 0, "folder type");
        var id = folder.GetProperty("id").GetGuid();
        Check(!File.Exists(Path.Combine(drive, id.ToString("N"))), "unexpected folder payload");
        return id;
    }
    var used = (await Json(await client.GetAsync("api/items"))).GetProperty("usedBytes").GetInt64();
    var parent = await Folder("旅行");
    var child = await Folder("照片", parent);
    var sibling = await Folder("照片");
    foreach (var name in new[] { "", "   ", " . ", "..", "a/b", "a\\b", new string('x',256) })
        await Status(await client.PostAsJsonAsync("api/folders", new { name }), 400);
    await Status(await client.PostAsJsonAsync("api/folders", new { name = " 照片 ", parentId = parent }), 409);
    await Status(await client.PostAsJsonAsync("api/folders", new { name = "x", parentId = fileId }), 404);
    await Status(await client.PatchAsJsonAsync("api/folders/" + parent, new { name = "照片" }), 409);
    await Status(await client.PatchAsJsonAsync("api/folders/" + parent, new { name = "冬日旅行" }), 204);
    await Status(await client.PatchAsJsonAsync("api/folders/" + fileId, new { name = "x" }), 404);
    await Status(await client.PatchAsJsonAsync("api/files/" + child, new { name = "x" }), 404);
    await Status(await client.GetAsync("api/files/" + child), 404);
    await Status(await client.PostAsync("api/files?name=x&parentId=" + fileId, new ByteArrayContent([1])), 404);
    await Status(await client.PostAsync("api/files?name=x&parentId=bad", new ByteArrayContent([1])), 400);
    await Status(await client.DeleteAsync("api/items/" + parent), 409);
    await Status(await client.PostAsJsonAsync("api/items/move", new { ids = new[] { parent }, parentId = child }), 409);
    await Status(await client.PostAsJsonAsync("api/items/move", new { ids = new[] { textId }, parentId = parent }), 400);
    await Status(await client.PostAsJsonAsync("api/items/move", new { ids = new[] { sibling, fileId }, parentId = parent }), 409);
    await Status(await client.PostAsJsonAsync("api/items/move", new { ids = new[] { fileId }, parentId = child }), 204);
    await Status(await client.PostAsJsonAsync("api/items/move", new { ids = new[] { fileId }, parentId = (Guid?)null }), 204);
    await Status(await client.DeleteAsync("api/items/" + sibling), 204);
    await Status(await client.PostAsync("api/files?name=x&parentId=" + sibling, new ByteArrayContent([1])), 404);
    Check((await Json(await client.GetAsync("api/items"))).GetProperty("usedBytes").GetInt64() == used, "folder quota");
    var nested = await Json(await client.PostAsync("api/files?name=nested.txt&parentId=" + child, new ByteArrayContent([1,2,3])));
    var nestedId = nested.GetProperty("id").GetGuid();
    Check(nested.GetProperty("parentId").GetGuid() == child, "streamed folder target");
    await Status(await client.DeleteAsync("api/items/" + child), 409);
    Console.WriteLine("PASS nested folders, validation, moves, rename, empty-only deletion and streaming destination");

    var chunk = RandomNumberGenerator.GetBytes(8192);
    var init = new { fileName = "分块.png", size = chunk.Length, sha256 = Hash(chunk), parentId = child };
    var upload = await Json(await client.PostAsJsonAsync("api/v2/uploads", init));
    var uploadPath = "api/v2/uploads/" + upload.GetProperty("uploadId").GetGuid();
    var rootInit = new { init.fileName, init.size, init.sha256 };
    var rootUpload = await Json(await client.PostAsJsonAsync("api/v2/uploads", rootInit));
    var rootPath = "api/v2/uploads/" + rootUpload.GetProperty("uploadId").GetGuid();
    Check(rootPath != uploadPath, "session leaked into another folder");
    await Status(await client.DeleteAsync(rootPath), 204);
    var transient = await Folder("临时");
    var stale = await Json(await client.PostAsJsonAsync("api/v2/uploads", new { init.fileName, init.size, init.sha256, parentId = transient }));
    var stalePath = "api/v2/uploads/" + stale.GetProperty("uploadId").GetGuid();
    await Status(await client.DeleteAsync("api/items/" + transient), 204);
    await Status(await client.PostAsync(stalePath + "/complete", null), 404);
    await Status(await client.DeleteAsync(stalePath), 204);
    await Status(await client.PostAsync(uploadPath + "/complete", null), 409);
    using var bad = new ByteArrayContent(chunk);
    bad.Headers.Add("X-Chunk-Sha256", Hash([]));
    await Status(await client.PutAsync(uploadPath + "/chunks/0", bad), 400);
    using var compressed = new MemoryStream();
    using (var gzip = new GZipStream(compressed, CompressionMode.Compress, true)) gzip.Write(chunk);
    using var good = new ByteArrayContent(compressed.ToArray());
    good.Headers.ContentEncoding.Add("gzip");
    good.Headers.Add("X-Chunk-Sha256", Hash(chunk));
    await Status(await client.PutAsync(uploadPath + "/chunks/0", good), 200);
    await Status(await stranger.GetAsync(uploadPath), 401);
    using var rememberedLogout = await client.PostAsync("api/logout", null);
    Check(ClearsCookie(rememberedLogout), "logout retained cookie");
    await Status(rememberedLogout, 204);
    stranger.DefaultRequestHeaders.Add("Cookie", session);
    await Status(await stranger.GetAsync(link), 401);
    await Status(await client.GetAsync("api/items"), 401);
    using var logout = await receiver.PostAsync("api/logout", null);
    Check(logout.StatusCode == HttpStatusCode.NoContent && !logout.Headers.Contains("Set-Cookie"), "temporary logout");
    await Status(await receiver.GetAsync("api/items"), 401);
    await Status(await stranger.GetAsync(fileUrl), 401);
    receiver.DefaultRequestHeaders.Authorization = null;
    var otherSession = await RememberLogin(receiver, password);
    Console.WriteLine("PASS gzip, bad checksum, incomplete upload and revoked login");

    Stop();
    // Simulate an index from before ParentId existed alongside newly created folders.
    var indexPath = Path.Combine(drive, "items.json");
    var oldIndex = JsonNode.Parse(File.ReadAllText(indexPath))!.AsArray();
    foreach (var entry in oldIndex.OfType<JsonObject>())
        if (entry["ParentId"] is null) entry.Remove("ParentId");
    File.WriteAllText(indexPath, oldIndex.ToJsonString());
    using var restored = await Start(null);
    restored.DefaultRequestHeaders.Add("Cookie", otherSession);
    await Status(await restored.GetAsync(link), 401);
    restored.DefaultRequestHeaders.Remove("Cookie");
    await RememberLogin(restored, password);
    Check(await restored.GetStringAsync("api/text/" + textId) == original, "text persistence");
    using var download = await restored.GetAsync(link);
    Check(download.Content.Headers.ContentDisposition?.FileNameStar == "新名字.bin", "rename persistence");
    Check(bytes.SequenceEqual(await download.Content.ReadAsByteArrayAsync()), "file persistence");
    Check((await Json(await restored.GetAsync(uploadPath))).GetProperty("uploadedBytes").GetInt64() == chunk.Length, "chunk restore");
    var finished = await Json(await restored.PostAsync(uploadPath + "/complete", null));
    var image = finished.GetProperty("item").GetProperty("id").GetGuid();
    Check(finished.GetProperty("item").GetProperty("parentId").GetGuid() == child, "chunk folder persistence");
    Check(chunk.SequenceEqual(await restored.GetByteArrayAsync("api/files/" + image + "/preview")), "preview payload");
    Check((await Json(await restored.PostAsJsonAsync("api/v2/uploads", init))).GetProperty("deduplicated").GetBoolean(), "dedup");
    var independent = await Json(await restored.PostAsJsonAsync("api/v2/uploads", rootInit));
    Check(!independent.GetProperty("deduplicated").GetBoolean(), "cross-folder dedup");
    await Status(await restored.DeleteAsync("api/v2/uploads/" + independent.GetProperty("uploadId").GetGuid()), 204);
    var items = (await Json(await restored.GetAsync("api/items"))).GetProperty("items").EnumerateArray()
        .ToDictionary(item => item.GetProperty("id").GetGuid());
    Check(items[parent].GetProperty("fileName").GetString() == "冬日旅行" &&
        items[child].GetProperty("parentId").GetGuid() == parent &&
        items[nestedId].GetProperty("parentId").GetGuid() == child &&
        items[fileId].GetProperty("parentId").ValueKind == JsonValueKind.Null, "legacy root and folder persistence");
    await Status(await restored.PostAsJsonAsync("api/items/move", new { ids = new[] { image }, parentId = (Guid?)null }), 204);
    foreach (var id in new[] { nestedId, child, parent })
        await Status(await restored.DeleteAsync("api/items/" + id), 204);
    Console.WriteLine("PASS restart, expired cookies, persistent login hash, saved data and chunk resume");

    for (var i = 0; i < 201; i++)
        await Status(await restored.PostAsJsonAsync("api/text", new { text = "文本 " + i }), 200);
    var snapshot = await Json(await restored.GetAsync("api/items"));
    Check(snapshot.GetProperty("items").GetArrayLength() == 205, "unexpected history eviction");
    foreach (var id in new[] { fileId, textId, image })
    {
        await Status(await restored.DeleteAsync("api/items/" + id), 204);
        Check(!File.Exists(Path.Combine(drive, id.ToString("N"))), "payload remained after deletion");
        await Status(await restored.DeleteAsync("api/items/" + id), 404);
    }
    await Status(await restored.GetAsync(link), 404);
    await Status(await restored.GetAsync("api/text/" + textId), 404);
    Check((await Json(await restored.GetAsync("api/items"))).GetProperty("usedBytes").GetInt64() < 4096, "quota not released");
    Check(File.ReadAllText(legacy) == "legacy", "legacy metadata modified");
    Console.WriteLine("PASS retention beyond 200 items, payload deletion, quota release and old data isolation");

    Stop();
    var replacement = Guid.NewGuid().ToString();
    using var reset = Launch(replacement, reset: true);
    await reset.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
    Check(reset.ExitCode == 0, "reset command");
    using var changed = await Start(null, defaultQuota: true);
    await Status(await changed.PostAsJsonAsync("api/login", new { password }), 401);
    await RememberLogin(changed, replacement);
    Check((await Json(await changed.GetAsync("api/items"))).GetProperty("quotaBytes").GetInt64() == 10L * 1024 * 1024 * 1024,
        "default quota");
    Check((await Json(await changed.GetAsync("api/items"))).GetProperty("items").GetArrayLength() == 202, "password change lost files");
    for (var i = 0; i < 8; i++)
        await Status(await changed.PostAsJsonAsync("api/login", new { password = "wrong" }), 401);
    await Status(await changed.PostAsJsonAsync("api/login", new { password = "wrong" }), 429);
    Console.WriteLine("PASS local password reset, deletion persistence and rate limiting");

    async Task<string?> Line() => await feed.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
}
finally
{
    Stop();
    Directory.Delete(root, true);
}

Process Launch(string? initial, bool reset = false, bool defaultQuota = false)
{
    var options = new ProcessStartInfo("dotnet")
    {
        WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true
    };
    options.ArgumentList.Add(server);
    if (reset) options.ArgumentList.Add("--set-password");
    options.Environment.Remove("TLS_CERT_PATH");
    options.Environment.Remove("DRIVE_PASSWORD");
    if (initial is not null) options.Environment["DRIVE_PASSWORD"] = initial;
    options.Environment["LISTEN_URL"] = "http://127.0.0.1:0";
    options.Environment["STORAGE_DIR"] = root;
    options.Environment["MAX_FILE_BYTES"] = (32 * 1024 * 1024).ToString();
    if (defaultQuota) options.Environment.Remove("ROOM_QUOTA_BYTES");
    else options.Environment["ROOM_QUOTA_BYTES"] = (38 * 1024 * 1024).ToString();
    options.Environment["MIN_FREE_BYTES"] = "0";
    return Process.Start(options)!;
}

async Task<HttpClient> Start(string? initial, bool defaultQuota = false)
{
    process = Launch(initial, defaultQuota: defaultQuota);
    var ready = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
    process.OutputDataReceived += (_, e) =>
    {
        if (e.Data is null) ready.TrySetException(new Exception("Server stopped before startup"));
        else if (e.Data.IndexOf("http://127.0.0.1:", StringComparison.Ordinal) is var i && i >= 0)
            ready.TrySetResult(new Uri(e.Data[i..].Trim()));
    };
    process.BeginOutputReadLine();
    return Browser(await ready.Task.WaitAsync(TimeSpan.FromSeconds(20)));
}

void Stop()
{
    if (process is null) return;
    if (!process.HasExited) process.Kill();
    process.WaitForExit();
    process.Dispose();
    process = null;
}

static HttpClient Browser(Uri url)
{
    var client = new HttpClient { BaseAddress = url, Timeout = TimeSpan.FromSeconds(30) };
    client.DefaultRequestHeaders.Add("X-Drive", "1");
    return client;
}

static bool ClearsCookie(HttpResponseMessage response)
{
    var cookie = response.Headers.GetValues("Set-Cookie").Single().ToLowerInvariant();
    return cookie.StartsWith("drive_session=;") && cookie.Contains("01 jan 1970") &&
        (!cookie.Contains("max-age=") || cookie.Contains("max-age=0"));
}

static async Task<string> RememberLogin(HttpClient client, string password)
{
    using var response = await client.PostAsJsonAsync("api/login", new { password, remember = true });
    Check(response.StatusCode == HttpStatusCode.NoContent, "cookie login");
    var cookie = response.Headers.GetValues("Set-Cookie").Single();
    Check(cookie.Contains("httponly", StringComparison.OrdinalIgnoreCase) &&
        cookie.Contains("max-age=86400", StringComparison.OrdinalIgnoreCase) &&
        cookie.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase), "cookie attributes");
    return cookie.Split(';')[0];
}

static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value));
static void Check(bool passed, string description)
{
    if (!passed) throw new Exception(description);
}

static async Task<JsonElement> Json(HttpResponseMessage response)
{
    using (response)
    {
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}

static async Task Status(HttpResponseMessage response, int expected)
{
    using (response)
    {
        if ((int)response.StatusCode != expected)
        {
            var path = response.RequestMessage?.RequestUri?.AbsolutePath;
            var error = response.IsSuccessStatusCode ? "" : await response.Content.ReadAsStringAsync();
            throw new Exception($"{path}: expected {expected}, got {response.StatusCode} {error}");
        }
    }
}
