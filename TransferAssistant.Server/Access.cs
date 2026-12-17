using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;

namespace TransferAssistant.Server;

internal sealed record PasswordFile(byte[] Salt, int Iterations, byte[] Hash)
{
    private const int WorkFactor = 600_000;

    public static PasswordFile Open(string directory, bool reset)
    {
        var path = Path.Combine(directory, "password.json");
        if (!reset && File.Exists(path))
        {
            var saved = JsonSerializer.Deserialize<PasswordFile>(File.ReadAllText(path));
            if (saved is not { Salt.Length: 16, Hash.Length: 32, Iterations: >= 100_000 and <= 5_000_000 })
                throw new InvalidDataException("密码文件异常，请在服务器上使用 --set-password 重设。");
            return saved;
        }

        var password = Environment.GetEnvironmentVariable("DRIVE_PASSWORD");
        if (password is null)
        {
            if (Console.IsInputRedirected)
                throw new InvalidOperationException("请先在服务器终端中设置网盘密码，或使用 DRIVE_PASSWORD 初始化。");
            Console.WriteLine("请为你的个人网盘设置登录密码（8～256 位，输入时隐藏）。");
            do
            {
                password = ReadHidden("新密码");
                if (!Valid(password)) Console.WriteLine("密码需要 8～256 位，不能全为空白。");
                else if (password == ReadHidden("确认密码")) break;
                else Console.WriteLine("两次密码不一致，请重试。");
            } while (true);
        }
        if (!Valid(password))
            throw new InvalidOperationException("DRIVE_PASSWORD 需要 8～256 位，不能全为空白。");

        var salt = RandomNumberGenerator.GetBytes(16);
        var file = new PasswordFile(salt, WorkFactor, Derive(password, salt, WorkFactor));
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var output = new FileStream(temporary, options))
            JsonSerializer.Serialize(output, file);
        File.Move(temporary, path, reset);
        Console.WriteLine("网盘密码已保存。");
        return file;
    }

    public bool Verify(string? password) => password is not null && Valid(password) &&
        CryptographicOperations.FixedTimeEquals(Hash, Derive(password, Salt, Iterations));

    private static byte[] Derive(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);

    private static bool Valid(string value) => value.Length is >= 8 and <= 256 && !string.IsNullOrWhiteSpace(value);

    private static string ReadHidden(string prompt)
    {
        Console.Write(prompt + " > ");
        var result = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                return result.ToString();
            }
            if (key.Key == ConsoleKey.Backspace && result.Length > 0) result.Length--;
            else if (!char.IsControl(key.KeyChar)) result.Append(key.KeyChar);
        }
    }
}

internal sealed class Sessions : IDisposable
{
    private const string Cookie = "drive_session";
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    private readonly Dictionary<(bool Remember, string Id), CancellationTokenSource> _sessions = new();
    private readonly MemoryCache _fileTickets = new(new MemoryCacheOptions { SizeLimit = 4096 });

    public IResult Login(HttpContext context, bool remember)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        lock (_sessions)
        {
            Prune();
            if (context.Request.Cookies[Cookie] is { } oldId) Remove((true, oldId));
            if (_sessions.Count >= 64) Remove(_sessions.Keys.First());
            _sessions.Add((remember, id), new CancellationTokenSource(Lifetime));
        }
        if (!remember)
        {
            if (context.Request.Cookies.ContainsKey(Cookie)) context.Response.Cookies.Delete(Cookie, Options(context));
            return Results.Ok(new { token = id });
        }
        context.Response.Cookies.Append(Cookie, id, Options(context, Lifetime));
        return Results.NoContent();
    }

    public void Logout(HttpContext context)
    {
        var key = Credential(context.Request);
        lock (_sessions) Remove(key);
        if (key.Remember) context.Response.Cookies.Delete(Cookie, Options(context));
    }

    private static (bool Remember, string Id) Credential(HttpRequest request)
    {
        if (!request.Headers.ContainsKey("Authorization")) return (true, request.Cookies[Cookie] ?? "");
        var header = request.Headers.Authorization.ToString();
        return (false, header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..] : "");
    }

    public bool Authenticate(HttpContext context, out CancellationToken expiry)
    {
        var key = Credential(context.Request);
        lock (_sessions)
        {
            if (_sessions.TryGetValue(key, out var session) && !session.IsCancellationRequested)
            {
                expiry = session.Token;
                return true;
            }
        }
        expiry = default;
        return false;
    }

    // Native downloads and media Range requests cannot attach an Authorization header.
    // Only grant GET access to this exact resource, never put a session ID in the URL.
    public IResult FileTicket(HttpContext context, Guid id, bool preview)
    {
        if (!Authenticate(context, out var expiry)) return Results.Unauthorized();
        var path = $"/api/files/{id}" + (preview ? "/preview" : "");
        var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var options = new MemoryCacheEntryOptions().SetSize(1)
            .SetSlidingExpiration(TimeSpan.FromMinutes(5))
            .AddExpirationToken(new CancellationChangeToken(expiry));
        _fileTickets.Set((path, ticket), expiry, options);
        return Results.Ok(new { url = $"{path}?ticket={ticket}" });
    }

    public bool CanReadFile(HttpRequest request) =>
        HttpMethods.IsGet(request.Method) && request.Query["ticket"].ToString() is { Length: 64 } ticket &&
        _fileTickets.TryGetValue((request.Path.Value, ticket), out CancellationToken expiry) && !expiry.IsCancellationRequested;

    private static CookieOptions Options(HttpContext context, TimeSpan? maxAge = null) => new()
    {
        HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = context.Request.IsHttps,
        Path = "/", MaxAge = maxAge
    };

    private void Prune()
    {
        foreach (var id in _sessions.Where(p => p.Value.IsCancellationRequested).Select(p => p.Key).ToArray())
            Remove(id);
    }

    private void Remove((bool Remember, string Id) id)
    {
        if (!_sessions.Remove(id, out var session)) return;
        session.Cancel();
        session.Dispose();
    }

    public void Dispose()
    {
        foreach (var session in _sessions.Values) session.Dispose();
        _fileTickets.Dispose();
    }
}
