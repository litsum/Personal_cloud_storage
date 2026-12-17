using System.Text.Json;
using System.Threading.Channels;

namespace TransferAssistant.Server;

public sealed record TransferItem(
    Guid Id, string Kind, string Sender, string? Text, string? FileName, long Size,
    DateTimeOffset CreatedAt, string Status, string Transport, string? Sha256 = null, bool Truncated = false,
    Guid? ParentId = null);

internal sealed class DriveException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

internal sealed class DriveStore
{
    private readonly string _directory;
    private readonly string _index;
    private readonly long _quota;
    private readonly object _gate = new();
    private readonly List<Channel<bool>> _subscribers = [];
    private List<TransferItem> _items;
    private long _usedBytes;

    public DriveStore(string directory, long quota)
    {
        _directory = directory;
        _index = Path.Combine(directory, "items.json");
        _quota = quota;
        // A damaged index must never be replaced with an empty one.
        _items = File.Exists(_index)
            ? JsonSerializer.Deserialize<List<TransferItem>>(File.ReadAllBytes(_index))
              ?? throw new InvalidDataException("网盘索引无法读取。")
            : [];
        _usedBytes = _items.Sum(item => item.Size);
    }

    public long UsedBytes { get { lock (_gate) return _usedBytes; } }

    public string PathFor(Guid id) => Path.Combine(_directory, id.ToString("N"));

    public static bool ValidName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 255 && name is not "." and not ".." &&
        !name.Any(c => char.IsControl(c) || c is '/' or '\\');

    // A null parent is the root, including for items saved before folders were supported.
    public void RequireFolder(Guid? parentId)
    {
        if (parentId is null) return;
        lock (_gate)
        {
            if (!_items.Exists(item => item.Id == parentId && item.Kind == "folder"))
                throw new DriveException(404, "目标文件夹不存在，请刷新后重试。");
        }
    }

    private void CheckFolderName(string name, Guid? parentId, Guid? except = null)
    {
        if (!ValidName(name))
            throw new DriveException(400, "文件夹名无效，请使用 1～255 个字符，不含路径分隔符。");
        if (_items.Exists(x => x.Kind == "folder" && x.ParentId == parentId && x.Id != except &&
            string.Equals(x.FileName, name, StringComparison.OrdinalIgnoreCase)))
            throw new DriveException(409, "当前目录已有同名文件夹。");
    }

    public TransferItem CreateFolder(string? name, Guid? parentId, string sender)
    {
        lock (_gate)
        {
            RequireFolder(parentId);
            var folderName = name?.Trim() ?? "";
            CheckFolderName(folderName, parentId);
            var item = new TransferItem(Guid.NewGuid(), "folder", sender, null, folderName, 0,
                DateTimeOffset.UtcNow, "已创建", "中继", ParentId: parentId);
            Commit([item, .. _items]);
            return item;
        }
    }

    public void Add(TransferItem item)
    {
        lock (_gate)
        {
            // The destination may have been deleted while the file was in flight.
            RequireFolder(item.ParentId);
            if (item.Size > _quota - _usedBytes) throw new DriveException(507, "网盘剩余容量不足。");
            Commit([item, .. _items]);
        }
    }

    public TransferItem? FindByHash(string hash, Guid? parentId)
    {
        lock (_gate)
        {
            RequireFolder(parentId);
            return _items.FirstOrDefault(item => item.Kind == "file" && item.ParentId == parentId &&
                string.Equals(item.Sha256, hash, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(PathFor(item.Id)));
        }
    }

    public object Snapshot(long maxFileBytes)
    {
        lock (_gate) return new { items = _items, usedBytes = _usedBytes, quotaBytes = _quota, maxFileBytes };
    }

    public IResult Read(Guid id, string kind, bool preview = false)
    {
        lock (_gate)
        {
            var item = _items.Find(x => x.Id == id && x.Kind == kind);
            if (item is null || !File.Exists(PathFor(id))) return Results.NotFound();
            var type = kind == "text" ? "text/plain; charset=utf-8" : "application/octet-stream";
            if (preview)
            {
                type = Path.GetExtension(item.FileName)?.ToLowerInvariant() switch
                {
                    ".jpg" or ".jpeg" => "image/jpeg",
                    ".png" => "image/png",
                    ".gif" => "image/gif",
                    ".webp" => "image/webp",
                    ".avif" => "image/avif",
                    ".mp4" or ".m4v" => "video/mp4",
                    ".webm" => "video/webm",
                    ".mp3" => "audio/mpeg",
                    ".wav" => "audio/wav",
                    ".ogg" => "audio/ogg",
                    ".m4a" => "audio/mp4",
                    _ => null
                };
                if (type is null) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
            }

            var file = new FileStream(PathFor(id), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return Results.File(file, type, preview ? null : item.FileName, enableRangeProcessing: true);
        }
    }

    public bool Rename(Guid id, string kind, string? name)
    {
        lock (_gate)
        {
            var index = _items.FindIndex(item => item.Id == id && item.Kind == kind);
            if (index < 0) return false;
            if (kind == "folder")
            {
                name = name?.Trim() ?? "";
                CheckFolderName(name, _items[index].ParentId, id);
            }
            else if (!ValidName(name))
                throw new DriveException(400, "文件名无效，请使用 1～255 个字符，不含路径分隔符。");
            var updated = new List<TransferItem>(_items);
            updated[index] = updated[index] with { FileName = name };
            Commit(updated);
            return true;
        }
    }

    public void Move(Guid[]? ids, Guid? parentId)
    {
        if (ids is not { Length: > 0 }) throw new DriveException(400, "请选择要移动的内容。");
        lock (_gate)
        {
            RequireFolder(parentId);
            var moving = ids.ToHashSet();
            var folders = _items.Where(x => x.Kind == "folder").ToDictionary(x => x.Id);
            for (var ancestor = parentId; ancestor.HasValue; ancestor = folders[ancestor.Value].ParentId)
                if (moving.Contains(ancestor.Value))
                    throw new DriveException(409, "不能将文件夹移动到自身或其子目录。");

            // Check the final set of siblings, including folders moved together, before saving anything.
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var updated = new List<TransferItem>(_items.Count);
            foreach (var item in _items)
            {
                var next = item;
                if (moving.Remove(item.Id))
                {
                    if (item.Kind is not ("folder" or "file")) throw new DriveException(400, "只能移动文件和文件夹。");
                    next = item with { ParentId = parentId };
                }
                if (next.ParentId == parentId && next.Kind == "folder" && !names.Add(next.FileName!))
                    throw new DriveException(409, "目标目录已有同名文件夹。");
                updated.Add(next);
            }
            if (moving.Count > 0) throw new DriveException(404, "所选内容已被删除。");
            Commit(updated);
        }
    }

    public bool Delete(Guid id)
    {
        lock (_gate)
        {
            var target = _items.Find(item => item.Id == id);
            if (target is null) return false;
            if (target.Kind == "folder" && _items.Exists(item => item.ParentId == id))
                throw new DriveException(409, "文件夹非空，请先清空文件夹。");
            var updated = _items.Where(item => item.Id != id).ToList();
            if (target.Kind == "folder")
            {
                Commit(updated);
                return true;
            }
            // Publish the new index before unlinking the payload. Restore the old index
            // on a sharing/permissions failure so the user can retry the deletion.
            Save(updated);
            try { File.Delete(PathFor(id)); }
            catch
            {
                Save(_items);
                throw;
            }
            Publish(updated);
            return true;
        }
    }

    public async Task WatchAsync(HttpContext context, CancellationToken expiry)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(expiry, context.RequestAborted);
        var channel = Channel.CreateBounded<bool>(1);
        lock (_gate) _subscribers.Add(channel);
        try
        {
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers["X-Accel-Buffering"] = "no";
            await context.Response.WriteAsync("data: ready\n\n", stop.Token);
            await context.Response.Body.FlushAsync(stop.Token);
            await foreach (var _ in channel.Reader.ReadAllAsync(stop.Token))
            {
                await context.Response.WriteAsync("data: changed\n\n", stop.Token);
                await context.Response.Body.FlushAsync(stop.Token);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { lock (_gate) _subscribers.Remove(channel); }
    }

    private void Commit(List<TransferItem> items)
    {
        Save(items);
        Publish(items);
    }

    private void Publish(List<TransferItem> items)
    {
        _items = items;
        _usedBytes = items.Sum(item => item.Size);
        foreach (var channel in _subscribers) channel.Writer.TryWrite(true);
    }

    private void Save(List<TransferItem> items)
    {
        var temporary = _index + ".tmp";
        using (var stream = File.Create(temporary))
            JsonSerializer.Serialize(stream, items);
        File.Move(temporary, _index, true);
    }
}
