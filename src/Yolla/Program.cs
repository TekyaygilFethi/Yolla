// Yolla — send photos, videos and files from any phone or browser straight to a folder on your PC.
//
//   GET  /                 upload page (wwwroot/index.html)
//   GET  /api/config       public: chunk size, whether a token is required, version
//   GET  /api/stats        file count + total bytes in the target folder
//   GET  /api/recent       last N uploaded files
//   GET  /api/exists       compare SHA-256 and look up the resumable offset
//   POST/DELETE /api/invite  issue or revoke the current upload-only invitation
//   GET/PUT /api/text      one temporary text shared between the owner's devices
//   PUT  /api/upload       one chunk (or the whole file); body is raw bytes, streamed straight to disk
//   GET  /api/outbox       list the Outbox folder (PC to device)
//   GET  /api/outbox/file  download / preview one Outbox file (range requests supported)
//   GET  /api/outbox/zip   several Outbox files as one streamed ZIP
//   GET  /api/files[/file|/zip]  optional owner access to uploads
//   GET  /healthz          liveness probe
//
// Everything is configured through environment variables — see README.md.

using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

// Published app: wwwroot sits next to Yolla.dll, so use that as content root no matter where it's started from.
// `dotnet run`: wwwroot is in the project directory (the default content root), so leave it alone.
var baseDir = AppContext.BaseDirectory;
var builder = Directory.Exists(Path.Combine(baseDir, "wwwroot"))
    ? WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = baseDir })
    : WebApplication.CreateBuilder(args);

// Uploads are streamed, so Kestrel's body limit is off (MAX_UPLOAD_MB below is the knob users get instead).
// Be patient with slow mobile connections.
builder.WebHost.ConfigureKestrel(o =>
{
    o.Limits.MaxRequestBodySize = null;
    o.Limits.MinRequestBodyDataRate = null;
    o.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(10);
    o.Limits.RequestHeadersTimeout = TimeSpan.FromMinutes(2);
});
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

var app = builder.Build();

// ---- configuration -------------------------------------------------------------------------

static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
static bool EnvFlag(string name) => Env(name) is "1" or "true" or "yes";
static int EnvInt(string name, int fallback, int min = 0) => int.TryParse(Env(name), out var v) && v >= min ? v : fallback;

var inContainer = Env("DOTNET_RUNNING_IN_CONTAINER") is "true";
var root        = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Env("UPLOAD_DIR") ?? (inContainer ? "/data" : "uploads")));
var token       = Env("UPLOAD_TOKEN");
var groupByDate = EnvFlag("GROUP_BY_DATE");
var chunkMb     = EnvInt("CHUNK_MB", 32, min: 1);
var maxUploadMb = EnvInt("MAX_UPLOAD_MB", 0);            // 0 = unlimited
var version     = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "dev";
var maxBytes    = maxUploadMb > 0 ? maxUploadMb * 1024L * 1024L : long.MaxValue;
var reserve     = EnvInt("MIN_FREE_MB", 0) * 1024L * 1024L;
var spaceLock   = new object();
long pendingWrites = 0;

// The Outbox is separate from uploaded files: drop files there on the PC, pick them up on the phone.
// Default: an "Outbox" folder inside the upload folder. SHARE_DIR=off disables the Receive tab entirely.
var shareCfg = Env("SHARE_DIR");
var share    = string.Equals(shareCfg, "off", StringComparison.OrdinalIgnoreCase) ? null
             : Path.TrimEndingDirectorySeparator(Path.GetFullPath(shareCfg ?? Path.Combine(root, "Outbox")));
if (share is not null && (IsWithin(share, root) || new DirectoryInfo(share).LinkTarget is not null))
    throw new InvalidOperationException("SHARE_DIR cannot contain the upload folder.");
var myFiles = token is not null && EnvFlag("MY_FILES");
var trash = Path.Combine(root, ".yolla-trash");
var familyEmail = Env("FAMILY_EMAIL");
var access = myFiles && Env("OWNER_EMAIL") is { } email && Env("ACCESS_TEAM") is { } team &&
    Regex.IsMatch(team, "^[a-z0-9-]+$") && Env("ACCESS_AUD") is { } audience
    ? new AccessIdentity(email, familyEmail, $"https://{team}.cloudflareaccess.com", audience) : null;
var shareInsideRoot = share is not null && IsWithin(root, share);
var excludeFromUploads = shareInsideRoot ? share : null;

Directory.CreateDirectory(root);
if (share is not null) { try { Directory.CreateDirectory(share); } catch (Exception e) { app.Logger.LogWarning("Outbox {Share} not available: {Error}", share, e.Message); share = null; } }
try { File.Delete(Path.Combine(root, ".yolla-write-test")); File.WriteAllText(Path.Combine(root, ".yolla-write-test"), ""); File.Delete(Path.Combine(root, ".yolla-write-test")); }
catch (Exception e) { app.Logger.LogCritical("Cannot write to {Root}: {Error}. Check the folder's permissions (PUID/PGID in Docker).", root, e.Message); return 1; }

app.Logger.LogInformation("Yolla {Version} — folder: {Root} | outbox: {Share} | token: {Token} | group by date: {Group} | chunk: {Chunk} MB | max file: {Max}",
    version, root, share ?? "off", token is null ? "OFF (anyone with the URL can upload!)" : "on", groupByDate, chunkMb, maxUploadMb > 0 ? $"{maxUploadMb} MB" : "unlimited");

// Abandoned partial uploads are removed after 3 days — at startup and every 6 hours.
CleanupStaleParts(root, TimeSpan.FromDays(3));
_ = Task.Run(async () =>
{
    using var timer = new PeriodicTimer(TimeSpan.FromHours(6));
    while (await timer.WaitForNextTickAsync()) CleanupStaleParts(root, TimeSpan.FromDays(3));
});

// ---- auth (optional) -----------------------------------------------------------------------
// Constant-time comparison, plus a small global brake on failed attempts so a leaked URL can't be
// brute-forced quickly (a 20+ character random token is out of reach anyway).

var authFailures = 0; var authWindow = DateTime.UtcNow;
Invitation? invitation = null;
string sharedText = "";
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["X-Frame-Options"] = "DENY";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";

    var path = ctx.Request.Path;
    if (path.StartsWithSegments("/api")) ctx.Response.Headers["Cache-Control"] = "no-store";
    if (access is not null && path.StartsWithSegments("/api") && ctx.Request.Headers.ContainsKey("Cf-Access-Jwt-Assertion"))
    {
        var role = await access.GetRole(ctx.Request);
        ctx.Items["role"] = role;
        // Never let a saved password or cookie elevate a family session.
        if (familyEmail is not null && role != AccessRole.Owner && !ctx.Request.Headers.ContainsKey("X-Yolla-Invite"))
        {
            var read = HttpMethods.IsGet(ctx.Request.Method) &&
                (path == "/api/config" || path == "/api/stats" || path == "/api/recent" || path == "/api/exists" ||
                 path == "/api/files" || path == "/api/files/file" || path == "/api/files/zip" ||
                 path == "/api/outbox" || path == "/api/outbox/file" || path == "/api/outbox/zip");
            var upload = HttpMethods.IsPut(ctx.Request.Method) && path == "/api/upload";
            if (role == AccessRole.Family && (read || upload)) { await next(); return; }
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
    }
    if (token is not null && path.StartsWithSegments("/api") && path != "/api/config")
    {
        var guestKey = ctx.Request.Headers["X-Yolla-Invite"].FirstOrDefault();
        var invite = Volatile.Read(ref invitation);
        if (guestKey is not null && invite is not null && invite.Expires > DateTimeOffset.UtcNow &&
            FixedTimeEquals(guestKey, invite.Key) &&
            ((path == "/api/exists" && HttpMethods.IsGet(ctx.Request.Method)) ||
             (path == "/api/upload" && HttpMethods.IsPut(ctx.Request.Method))))
        {
            ctx.Items["guest"] = invite;
        }
        else
        {
            var given = ctx.Request.Headers["X-Upload-Token"].FirstOrDefault()
                        ?? ctx.Request.Query["token"].FirstOrDefault()
                        ?? (HttpMethods.IsGet(ctx.Request.Method) ? ctx.Request.Cookies["yolla_token"] : null)
                        ?? "";
            if (guestKey is null && FixedTimeEquals(given, token)) { await next(); return; }
            if (DateTime.UtcNow - authWindow > TimeSpan.FromMinutes(1)) { authWindow = DateTime.UtcNow; authFailures = 0; }
            var n = Interlocked.Increment(ref authFailures);
            await Task.Delay(n > 20 ? 5000 : 500, ctx.RequestAborted);
            ctx.Response.StatusCode = n > 20 ? StatusCodes.Status429TooManyRequests : StatusCodes.Status401Unauthorized;
            await ctx.Response.WriteAsJsonAsync(new { error = n > 20 ? "too many failed attempts" : "unauthorized" });
            return;
        }
    }
    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles();

// ---- endpoints -----------------------------------------------------------------------------

app.MapGet("/healthz", () => Results.Text("ok"));

app.MapGet("/api/config", (HttpContext ctx) => new
{
    name = "Yolla",
    version,
    chunkBytes = (long)chunkMb * 1024 * 1024,
    maxBytes = maxUploadMb > 0 ? maxBytes : 0,
    tokenRequired = token is not null && ctx.Items["role"] is not AccessRole.Family,
    family = ctx.Items["role"] is AccessRole.Family,
    publicUrl = Env("YOLLA_PUBLIC_URL"),
    groupByDate,
    myFiles,
    outbox = share is not null,
    outboxPath = share is null ? null : shareInsideRoot ? Path.GetRelativePath(root, share) : share,
});

// One link at a time. Keep secrets off disk and out of request URLs.
app.MapPost("/api/invite", (HttpRequest req) =>
{
    if (token is null || !req.Headers.ContainsKey("X-Upload-Token")) return Results.StatusCode(403);
    var invite = new Invitation(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24)),
        DateTimeOffset.UtcNow.AddHours(1), "Guest-" + Guid.NewGuid().ToString("N")[..12]);
    Volatile.Write(ref invitation, invite);
    return Results.Ok(new { key = invite.Key, expires = invite.Expires });
});
app.MapDelete("/api/invite", () =>
{
    Volatile.Write(ref invitation, null);
    return Results.NoContent();
});

app.MapGet("/api/text", () => Results.Ok(new { text = Volatile.Read(ref sharedText) }));
app.MapPut("/api/text", async (HttpRequest req, CancellationToken ct) =>
{
    if (token is null || !req.Headers.ContainsKey("X-Upload-Token")) return Results.StatusCode(403);
    using var buffer = new MemoryStream();
    try { await CopyBoundedAsync(req.Body, buffer, 16 * 1024, ct); }
    catch (InvalidDataException) { return Results.StatusCode(413); }
    Volatile.Write(ref sharedText, Encoding.UTF8.GetString(buffer.ToArray()));
    return Results.NoContent();
});

// Folder statistics are O(files), so cache them briefly — the page asks after every batch.
var statsCache = new ConcurrentDictionary<string, (DateTime at, int count, long bytes)>();
app.MapGet("/api/stats", (string? album) =>
{
    var dir = AlbumDir(root, album);
    if (IsWithin(trash, dir) || HasLink(root, dir)) return Results.BadRequest();
    if (statsCache.TryGetValue(dir, out var c) && DateTime.UtcNow - c.at < TimeSpan.FromSeconds(10))
        return Results.Ok(new { c.count, c.bytes, freeBytes = FreeBytes(root), reserve });
    long bytes = 0; var count = 0;
    if (Directory.Exists(dir)) foreach (var f in EnumerateUploads(dir, excludeFromUploads)) { count++; bytes += f.Length; }
    statsCache[dir] = (DateTime.UtcNow, count, bytes);
    return Results.Ok(new { count, bytes, freeBytes = FreeBytes(root), reserve });
});

// Files saved by this process, newest first (falls back to the folder listing after a restart).
var recent = new ConcurrentQueue<RecentItem>();
app.MapGet("/api/recent", (string? album, int? n) =>
{
    var dir = AlbumDir(root, album);
    if (IsWithin(trash, dir) || HasLink(root, dir)) return Results.BadRequest();
    var take = Math.Clamp(n ?? 20, 1, 200);
    var prefix = dir == root ? "" : Path.GetRelativePath(root, dir).Replace('\\', '/') + "/";
    var mem = recent.Reverse().Where(r => r.Path.StartsWith(prefix, StringComparison.Ordinal) && File.Exists(Path.Combine(root, r.Path)))
        .Select(r => new { name = r.Path[prefix.Length..], bytes = r.Bytes, modified = r.At }).Take(take).ToList();
    if (mem.Count > 0 || !Directory.Exists(dir)) return Results.Ok(mem);
    var disk = EnumerateUploads(dir, excludeFromUploads).OrderByDescending(f => f.LastWriteTimeUtc).Take(take)
        .Select(f => new { name = Path.GetRelativePath(dir, f.FullName).Replace('\\', '/'), bytes = f.Length, modified = f.LastWriteTimeUtc });
    return Results.Ok(disk);
});

// Each link owns an isolated folder. Validate the whole path before creating anything.
string? UploadDirectory(HttpRequest req, string? album, long? mtime, string? folder)
{
    var guest = req.HttpContext.Items["guest"] as Invitation;
    if (mtime is > 253402300799999) return null;
    var dir = TargetDir(root, guest?.Folder ?? album, mtime, groupByDate);
    if (!string.IsNullOrEmpty(folder))
    {
        var parts = folder.Split('/');
        if (folder.Length > 1024 || parts.Length > 32) return null;
        foreach (var part in parts)
        {
            if (part.Length == 0 || SafeName(part) != part) return null;
            dir = Path.Combine(dir, part);
        }
    }
    if (share is not null && IsWithin(share, dir)) return null;
    return IsWithin(trash, dir) || HasLink(root, dir) ? null : dir;
}

app.MapGet("/api/exists", async (HttpRequest req, string name, long size, long? mtime, string? album,
    string? folder, string? id, CancellationToken ct) =>
{
    var dir = UploadDirectory(req, album, mtime, folder);
    var hash = req.Headers["X-File-SHA256"].FirstOrDefault()?.ToLowerInvariant();
    if (size < 0 || dir is null || !ValidHash(hash)) return Results.BadRequest();
    if (size > maxBytes) return Results.StatusCode(413);
    var final = Path.Combine(dir, SafeName(name));
    // A name and size match alone is never enough to skip a file.
    if (hash is not null)
    {
        foreach (var candidate in ExistingCopies(final))
        {
            var info = new FileInfo(candidate);
            if (info.LinkTarget is not null || info.Length != size) continue;
            await using var stream = info.OpenRead();
            if (await FileHash(stream, ct) == hash)
                return Results.Ok(new { exists = true, partial = 0, sha256 = hash });
        }
    }
    long partial = 0;
    if (SafeId(id) is { } sid)
    {
        var part = PartPath(dir, sid, hash);
        if (File.Exists(part) && new FileInfo(part).LinkTarget is null) partial = new FileInfo(part).Length;
    }
    return Results.Ok(new { exists = false, partial });
});

// One chunk. size+offset+id => chunked/resumable. Without size => whole file in one request (curl-friendly).
app.MapPut("/api/upload", async (HttpRequest req, string name, long? size, long? offset, string? id,
    long? mtime, string? album, string? folder, CancellationToken ct) =>
{
    var off = offset ?? 0;
    if (off < 0 || (size is { } s0 && (s0 < 0 || off > s0))) return Results.BadRequest(new { error = "bad offset/size" });
    if ((size ?? req.ContentLength ?? 0) > maxBytes || off > maxBytes) return Results.StatusCode(413);
    var dir = UploadDirectory(req, album, mtime, folder);
    var hash = req.Headers["X-File-SHA256"].FirstOrDefault()?.ToLowerInvariant();
    if (dir is null || !ValidHash(hash) || (req.HttpContext.Items["guest"] is not null && hash is null))
        return Results.BadRequest();
    var sid = SafeId(id) ?? Guid.NewGuid().ToString("N");
    var part = PartPath(dir, sid, hash);
    if (new FileInfo(part).LinkTarget is not null) return Results.BadRequest();

    // Account for concurrent writes. Other processes may still consume disk space.
    var allowance = maxBytes - off;
    long reserved = 0;
    if (reserve > 0)
    {
        lock (spaceLock)
        {
            var available = (FreeBytes(root) ?? 0) - reserve - pendingWrites;
            if (available < 0 || (size - off ?? req.ContentLength ?? 0) > available)
                return Results.StatusCode(507);
            allowance = Math.Min(allowance, available);
            reserved = Math.Min(req.ContentLength ?? allowance, allowance);
            pendingWrites += reserved;
        }
    }

    long received;
    string? actual = null;
    try
    {
        Directory.CreateDirectory(dir);
        await using var fs = new FileStream(part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1 << 16, useAsync: true);
        if (fs.Length != off)
            return Results.Json(new { error = "offset mismatch", received = fs.Length }, statusCode: StatusCodes.Status409Conflict);
        fs.Seek(off, SeekOrigin.Begin);
        await CopyBoundedAsync(req.Body, fs, allowance, ct);
        received = fs.Length;
        if (hash is not null && (size is null || received == size))
        {
            fs.Position = 0;
            actual = await FileHash(fs, ct);
        }
    }
    catch (OperationCanceledException)
    {
        return Results.StatusCode(499);
    }
    catch (InvalidDataException)
    {
        File.Delete(part);
        return Results.StatusCode(allowance < maxBytes - off ? 507 : 413);
    }
    finally
    {
        if (reserved > 0) lock (spaceLock) pendingWrites -= reserved;
    }

    if (size is { } total && received > total)
    {
        File.Delete(part);
        return Results.BadRequest(new { error = "received more than declared size" });
    }
    if (size is { } t && received < t)
        return Results.Ok(new { done = false, received });

    if (hash != actual)
    {
        File.Delete(part);
        return Results.Json(new { error = "SHA-256 mismatch" }, statusCode: 422);
    }

    // Complete: move into place under a unique name (retry if two same-named files finish at once),
    // then restore the original timestamp.
    string final;
    for (var attempt = 0; ; attempt++)
    {
        final = UniquePath(dir, SafeName(name));
        try { File.Move(part, final, overwrite: false); break; }
        catch (IOException) when (attempt < 5 && File.Exists(final)) { }
    }
    if (mtime is > 0)
    {
        var ts = DateTimeOffset.FromUnixTimeMilliseconds(mtime.Value).UtcDateTime;
        try { File.SetLastWriteTimeUtc(final, ts); File.SetCreationTimeUtc(final, ts); } catch { /* some mounts refuse */ }
    }
    var rel = Path.GetRelativePath(root, final).Replace('\\', '/');
    recent.Enqueue(new RecentItem(rel, received, DateTime.UtcNow));
    while (recent.Count > 500) recent.TryDequeue(out _);
    statsCache.Clear();
    app.Logger.LogInformation("saved {File} ({Bytes:N0} bytes)", rel, received);
    return Results.Ok(new { done = true, received, saved = rel, sha256 = actual });
});

// ---- Downloads ------------------------------------------------------------------

var mime = new FileExtensionContentTypeProvider();

if (share is not null) MapDownloads("/api/outbox", share, null);
if (myFiles) MapDownloads("/api/files", root, excludeFromUploads);

if (access is not null)
{
    app.MapPost("/api/files/trash", (HttpRequest req, string path) =>
    {
        if (!req.Headers.ContainsKey("X-Upload-Token") || req.HttpContext.Items["role"] is not AccessRole.Owner)
            return Results.StatusCode(403);
        var file = ResolveInside(root, path);
        if (file is null || (excludeFromUploads is not null && IsWithin(excludeFromUploads, file)) || !File.Exists(file))
            return Results.NotFound();

        // Unique batch directory preserves the original path without overwriting earlier copies.
        var target = Path.Combine(trash, Guid.NewGuid().ToString("N"), Path.GetRelativePath(root, file));
        if (HasLink(root, trash)) return Results.Conflict();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(file, target, overwrite: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Results.Conflict(); }
        statsCache.Clear();
        return Results.NoContent();
    });
}

void MapDownloads(string prefix, string basePath, string? excluded)
{
    bool Excluded(string path) => excluded is not null && IsWithin(excluded, path);
    string? ResolveDownload(string? path)
    {
        var full = ResolveInside(basePath, path);
        return full is null || Excluded(full) ? null : full;
    }

    app.MapGet(prefix, (HttpRequest req, string? path) =>
    {
        var dir = ResolveDownload(path);
        if (dir is null || !Directory.Exists(dir)) return Results.NotFound(new { error = "no such folder" });
        var di = new DirectoryInfo(dir);
        var folders = di.EnumerateDirectories().Where(d => !d.Name.StartsWith('.') && d.LinkTarget is null && !Excluded(d.FullName)).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .Select(d => new { name = d.Name, dir = true, bytes = 0L, modified = d.LastWriteTimeUtc });
        var files = di.EnumerateFiles().Where(f => !f.Name.StartsWith('.') && !f.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase) && f.LinkTarget is null).OrderByDescending(f => f.LastWriteTimeUtc)
            .Select(f => new { name = f.Name, dir = false, bytes = f.Length, modified = f.LastWriteTimeUtc });
        var canTrash = basePath == root && req.HttpContext.Items["role"] is AccessRole.Owner;
        return Results.Ok(new { canTrash, path = Path.GetRelativePath(basePath, dir) is "." ? "" : Path.GetRelativePath(basePath, dir).Replace('\\', '/'), items = folders.Concat(files) });
    });

    app.MapGet(prefix + "/file", (HttpResponse response, string path, bool? dl) =>
    {
        var file = ResolveDownload(path);
        if (file is null || !File.Exists(file) || Path.GetFileName(file).StartsWith('.')) return Results.NotFound();
        var type = mime.TryGetContentType(file, out var t) ? t : "application/octet-stream";
        response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'; img-src 'self'; media-src 'self'";
        var inline = (type.StartsWith("image/") && type != "image/svg+xml") || type.StartsWith("video/") ||
                     type.StartsWith("audio/") || type is "application/pdf" or "text/plain";
        return Results.File(file, type, dl is true || !inline ? Path.GetFileName(file) : null, enableRangeProcessing: true);
    });

    // Streams the ZIP straight to the response; nothing is buffered. Folders are included recursively.
    app.MapGet(prefix + "/zip", async (HttpContext ctx, string[] p) =>
    {
        var files = new List<string>();
        foreach (var raw in p)
        {
            var full = ResolveDownload(raw);
            if (full is null) continue;
            if (File.Exists(full)) files.Add(full);
            else if (Directory.Exists(full)) files.AddRange(VisibleFiles(full, excluded));
        }
        files = files.Where(f => !Path.GetFileName(f).StartsWith('.') && !f.EndsWith(".part")).Distinct().ToList();
        if (files.Count == 0) { ctx.Response.StatusCode = 404; return; }
        ctx.Response.ContentType = "application/zip";
        ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"yolla-{DateTime.Now:yyyyMMdd-HHmm}.zip\"";
        // ZipArchive writes its small headers synchronously; Kestrel forbids that unless told otherwise.
        var bodyControl = ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpBodyControlFeature>();
        if (bodyControl is not null) bodyControl.AllowSynchronousIO = true;
        using var zip = new ZipArchive(ctx.Response.Body, ZipArchiveMode.Create, leaveOpen: true);
        foreach (var f in files)
        {
            var entry = zip.CreateEntry(Path.GetRelativePath(basePath, f).Replace('\\', '/'), CompressionLevel.NoCompression);
            entry.LastWriteTime = File.GetLastWriteTime(f);
            await using var es = entry.Open();
            await using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
            await fs.CopyToAsync(es, ctx.RequestAborted);
        }
    });
}

app.Run();
return 0;

// ---- helpers -------------------------------------------------------------------------------

static bool FixedTimeEquals(string a, string b)
{
    var x = Encoding.UTF8.GetBytes(a); var y = Encoding.UTF8.GetBytes(b);
    return x.Length == y.Length && CryptographicOperations.FixedTimeEquals(x, y);
}

// Stream the body to disk without buffering; stop (and fail) if it exceeds the remaining allowance.
static async Task CopyBoundedAsync(Stream from, Stream to, long allowance, CancellationToken ct)
{
    var buf = new byte[1 << 16];
    long total = 0;
    int n;
    while ((n = await from.ReadAsync(buf, ct)) > 0)
    {
        total += n;
        if (total > allowance) throw new InvalidDataException("upload exceeds MAX_UPLOAD_MB");
        await to.WriteAsync(buf.AsMemory(0, n), ct);
    }
}

// The target folder is usually a Windows bind mount, so strip Windows-invalid characters too.
static string SafeName(string name)
{
    name = name.Trim();
    var slash = name.LastIndexOfAny(['/', '\\']);
    if (slash >= 0) name = name[(slash + 1)..];
    var sb = new StringBuilder(name.Length);
    foreach (var c in name) sb.Append(c < 32 || "<>:\"/\\|?*".Contains(c) ? '_' : c);
    var s = sb.ToString().TrimEnd('.', ' ');
    if (s.Length > 200) s = s[..200];
    return string.IsNullOrWhiteSpace(s) || s.StartsWith(".yolla-") ? "file" + s : s;
}

// A user-supplied relative path, resolved strictly inside `baseDir` (or null if it escapes).
static string? ResolveInside(string baseDir, string? rel)
{
    rel = (rel ?? "").Replace('\\', '/').Trim('/');
    if (rel.Length == 0) return baseDir;
    if (rel.Split('/').Any(s => s.StartsWith('.') || s.Contains(':') || s.EndsWith(".part", StringComparison.OrdinalIgnoreCase))) return null;
    var full = Path.GetFullPath(Path.Combine(baseDir, rel));
    return full.StartsWith(baseDir + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !HasLink(baseDir, full) ? full : null;
}

static IEnumerable<string> VisibleFiles(string dir, string? excluded)
{
    foreach (var item in new DirectoryInfo(dir).EnumerateFileSystemInfos())
    {
        if (excluded is not null && IsWithin(excluded, item.FullName)) continue;
        if (item.Name.StartsWith('.') || item.LinkTarget is not null || item.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) continue;
        if (item is DirectoryInfo)
        {
            foreach (var child in VisibleFiles(item.FullName, excluded)) yield return child;
        }
        else yield return item.FullName;
    }
}

static string? SafeId(string? id) => id is not null && Regex.IsMatch(id, "^[A-Za-z0-9]{1,40}$") ? id : null;

static string PartPath(string dir, string id, string? hash) =>
    Path.Combine(dir, hash is null ? $".yolla-{id}.part" : $".yolla-{id}-{hash}.part");

static bool ValidHash(string? hash) => hash is null || (hash.Length == 64 && hash.All(char.IsAsciiHexDigit));
static async Task<string> FileHash(Stream stream, CancellationToken ct) =>
    Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));

static long? FreeBytes(string root)
{
    try { return new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(root)! : root).AvailableFreeSpace; }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
}

static bool IsWithin(string parent, string path) =>
    path.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
    path.StartsWith(Path.TrimEndingDirectorySeparator(parent) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

static bool HasLink(string root, string path)
{
    for (var current = path; current != root; current = Path.GetDirectoryName(current)!)
        if (current is null || new FileInfo(current).LinkTarget is not null || new DirectoryInfo(current).LinkTarget is not null) return true;
    return false;
}

static IEnumerable<string> ExistingCopies(string final)
{
    if (!File.Exists(final)) yield break;
    yield return final;
    var stem = Path.GetFileNameWithoutExtension(final);
    var ext = Path.GetExtension(final);
    var dir = Path.GetDirectoryName(final)!;
    for (var i = 1; ; i++)
    {
        var copy = Path.Combine(dir, $"{stem} ({i}){ext}");
        if (!File.Exists(copy)) yield break;
        yield return copy;
    }
}

static string AlbumDir(string root, string? album)
{
    if (string.IsNullOrWhiteSpace(album)) return root;
    var a = SafeName(album).Replace("..", "_");
    var full = Path.GetFullPath(Path.Combine(root, a));
    return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? full : root;
}

static string TargetDir(string root, string? album, long? mtime, bool groupByDate)
{
    var dir = AlbumDir(root, album);
    if (!groupByDate) return dir;
    var d = mtime is > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(mtime.Value).UtcDateTime : DateTime.UtcNow;
    return Path.Combine(dir, d.ToString("yyyy"), d.ToString("yyyy-MM"));
}

// "IMG_0001.JPG" already there but different? -> "IMG_0001 (1).JPG". Never overwrite.
static string UniquePath(string dir, string name)
{
    var path = Path.Combine(dir, name);
    if (!File.Exists(path)) return path;
    var stem = Path.GetFileNameWithoutExtension(name);
    var ext = Path.GetExtension(name);
    for (var i = 1; ; i++)
    {
        var p = Path.Combine(dir, $"{stem} ({i}){ext}");
        if (!File.Exists(p)) return p;
    }
}

IEnumerable<FileInfo> EnumerateUploads(string dir, string? exclude) =>
    new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
        .Where(f => !IsWithin(trash, f.FullName) && !f.Name.EndsWith(".part") && (exclude is null || !f.FullName.StartsWith(exclude + Path.DirectorySeparatorChar, StringComparison.Ordinal)));

void CleanupStaleParts(string root, TimeSpan olderThan)
{
    try
    {
        var cutoff = DateTime.UtcNow - olderThan;
        foreach (var f in new DirectoryInfo(root).EnumerateFiles(".yolla-*.part", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            if (!IsWithin(trash, f.FullName) && f.LastWriteTimeUtc < cutoff) { try { f.Delete(); } catch { } }
    }
    catch { }
}

record Invitation(string Key, DateTimeOffset Expires, string Folder);
record RecentItem(string Path, long Bytes, DateTime At);

// A shared Yolla password or a plain email header is insufficient for destructive actions.
enum AccessRole { None, Owner, Family }

sealed class AccessIdentity(string email, string? family, string issuer, string audience)
{
    static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(5) };
    readonly JsonWebTokenHandler handler = new();
    readonly SemaphoreSlim refresh = new(1);
    ICollection<SecurityKey>? keys;
    DateTimeOffset retryAt;

    public async Task<AccessRole> GetRole(HttpRequest req)
    {
        var assertion = req.Headers["Cf-Access-Jwt-Assertion"].ToString();
        if (!handler.CanReadToken(assertion)) return AccessRole.None;
        await refresh.WaitAsync(req.HttpContext.RequestAborted);
        try
        {
            if (DateTimeOffset.UtcNow >= retryAt)
            {
                retryAt = DateTimeOffset.UtcNow.AddMinutes(1);
                keys = null;
                var json = await Client.GetStringAsync(issuer + "/cdn-cgi/access/certs");
                keys = new JsonWebKeySet(json).GetSigningKeys();
                retryAt = DateTimeOffset.UtcNow.AddMinutes(15);
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or ArgumentException)
        {
            return AccessRole.None;
        }
        finally { refresh.Release(); }
        if (keys is null) return AccessRole.None;
        var result = await handler.ValidateTokenAsync(assertion, new TokenValidationParameters
        {
            ValidIssuer = issuer, ValidAudience = audience, ValidateIssuerSigningKey = true,
            IssuerSigningKeys = keys, ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            ValidateLifetime = true, ClockSkew = TimeSpan.Zero
        });
        if (!result.IsValid) return AccessRole.None;
        var address = result.ClaimsIdentity.FindFirst("email")?.Value;
        if (string.IsNullOrEmpty(address)) return AccessRole.None;
        if (address.Equals(email, StringComparison.OrdinalIgnoreCase)) return AccessRole.Owner;
        return address.Equals(family, StringComparison.OrdinalIgnoreCase) ? AccessRole.Family : AccessRole.None;
    }
}
