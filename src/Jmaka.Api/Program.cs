using System.Text;
using System.Text.Json;
using System.Net;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.FileProviders;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Processing;
using Jmaka.Api.Services;
using Jmaka.Api.Security;
using Jmaka.Api.Storage;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.StaticFiles;
using System.Threading.RateLimiting;

// Jmaka Minimal API entry point.
// RU: Этот файл настраивает веб-приложение и описывает все HTTP‑эндпоинты и работу с файловым хранилищем.
// EN: This file configures the web app and declares all HTTP endpoints and how runtime storage is organized.
var builder = WebApplication.CreateBuilder(args);

const long MaxUploadBytes = 75L * 1024 * 1024; // 75 MB
const long MaxVideoUploadBytes = 1536L * 1024 * 1024; // 1.5 GB

// Ширина миниатюры для превью (используется в UI, чтобы не грузить оригиналы)
const int PreviewWidthPx = 320;

// Целевые ширины для ресайза изображений
var resizeWidths = new[] { 1280, 1920, 2440 };

// Лимиты на multipart/form-data
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = MaxVideoUploadBytes;
});

// Лимиты на размер тела запроса (Kestrel/IIS)
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = MaxVideoUploadBytes;
});

// Add services to the container.
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();
builder.Services.AddAntiforgery();
builder.Services.AddRazorPages();

builder.Services.AddRateLimiter(options =>
{
    options.AddConcurrencyLimiter("audio-preview", limiter => limiter.PermitLimit = 2);
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 180,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy("media", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 12,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy("media-interactive", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 120,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
});
builder.Services.AddSingleton<ImagePipelineService>();
builder.Services.Configure<FfmpegQueueOptions>(builder.Configuration.GetSection("Ffmpeg"));
builder.Services.AddSingleton<FfmpegJobQueueService>();
builder.Services.AddSingleton<IFfmpegJobQueue>(sp => sp.GetRequiredService<FfmpegJobQueueService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<FfmpegJobQueueService>());
builder.Services.AddSingleton<UploadNormalizeQueueService>();
builder.Services.AddSingleton<IUploadNormalizeQueue>(sp => sp.GetRequiredService<UploadNormalizeQueueService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<UploadNormalizeQueueService>());
builder.Services.AddHostedService<StorageMaintenanceService>();

var app = builder.Build();
var accessControl = BasicAccessControlOptions.FromEnvironment(app.Environment.IsDevelopment());

// Optional base path (e.g. "/jmaka") for running behind Nginx under a sub-path.
// If not set or equals "/" -> app is mounted at root.
var basePath = Environment.GetEnvironmentVariable("JMAKA_BASE_PATH");
if (!string.IsNullOrWhiteSpace(basePath) && basePath != "/")
{
    if (!basePath.StartsWith('/'))
    {
        basePath = "/" + basePath;
    }

    basePath = basePath.TrimEnd('/');
    if (basePath.Length > 1)
    {
        app.UsePathBase(basePath);
    }
}

// Ensure directories exist
// Важно для деплоя: данные (upload/resized/preview/data) можно вынести из папки приложения.
// По умолчанию всё остаётся рядом с приложением (ContentRootPath).
var storageRoot = Environment.GetEnvironmentVariable("JMAKA_STORAGE_ROOT");
if (string.IsNullOrWhiteSpace(storageRoot))
{
    storageRoot = app.Environment.ContentRootPath;
}

var uploadDir = Path.Combine(storageRoot, "upload");
var uploadOriginalDir = Path.Combine(storageRoot, "upload-original");
var resizedDir = Path.Combine(storageRoot, "resized");
var previewDir = Path.Combine(storageRoot, "preview");
var splitDir = Path.Combine(storageRoot, "split");
var split3Dir = Path.Combine(storageRoot, "split3");
var oknoFixDir = Path.Combine(storageRoot, "oknofix");
var oknoScaleDir = Path.Combine(storageRoot, "oknoscale");
var editsDir = Path.Combine(storageRoot, "edits");
var editsPreviewDir = Path.Combine(storageRoot, "edits-preview");
var videoDir = Path.Combine(storageRoot, "video");
var videoOutDir = Path.Combine(storageRoot, "video-out");
var videoOverlayDir = Path.Combine(storageRoot, "video-overlays");
var dataDir = Path.Combine(storageRoot, "data");
var historyPath = Path.Combine(dataDir, "history.json");
var compositesPath = Path.Combine(dataDir, "composites.json");
var videoHistoryPath = Path.Combine(dataDir, "video-history.json");
var overlayNamesPath = Path.Combine(dataDir, "video-overlay-names.json");
Directory.CreateDirectory(uploadDir);
Directory.CreateDirectory(uploadOriginalDir);
Directory.CreateDirectory(resizedDir);
Directory.CreateDirectory(previewDir);
Directory.CreateDirectory(splitDir);
Directory.CreateDirectory(split3Dir);
Directory.CreateDirectory(oknoFixDir);
Directory.CreateDirectory(oknoScaleDir);
Directory.CreateDirectory(editsDir);
Directory.CreateDirectory(editsPreviewDir);
Directory.CreateDirectory(videoDir);
Directory.CreateDirectory(videoOutDir);
Directory.CreateDirectory(videoOverlayDir);
Directory.CreateDirectory(dataDir);
foreach (var w in resizeWidths)
{
    Directory.CreateDirectory(Path.Combine(resizedDir, w.ToString()));
}

var historyStore = new AtomicJsonFileStore<List<UploadHistoryItem>>(
    historyPath,
    static () => [],
    app.Services.GetRequiredService<ILogger<AtomicJsonFileStore<List<UploadHistoryItem>>>>());
var compositesStore = new AtomicJsonFileStore<List<CompositeHistoryItem>>(
    compositesPath,
    static () => [],
    app.Services.GetRequiredService<ILogger<AtomicJsonFileStore<List<CompositeHistoryItem>>>>());
var videoHistoryStore = new AtomicJsonFileStore<List<VideoHistoryItem>>(
    videoHistoryPath,
    static () => [],
    app.Services.GetRequiredService<ILogger<AtomicJsonFileStore<List<VideoHistoryItem>>>>());
var overlayNamesStore = new AtomicJsonFileStore<Dictionary<string, string>>(
    overlayNamesPath,
    static () => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
    app.Services.GetRequiredService<ILogger<AtomicJsonFileStore<Dictionary<string, string>>>>());

await historyStore.InitializeAsync();
await compositesStore.InitializeAsync();
await videoHistoryStore.InitializeAsync();
await overlayNamesStore.InitializeAsync();

// Retention: delete entries/files older than N hours (default 48h)
var retentionHours = 48;
var retentionEnv = Environment.GetEnvironmentVariable("JMAKA_RETENTION_HOURS");
if (!string.IsNullOrWhiteSpace(retentionEnv)
    && int.TryParse(retentionEnv, out var parsedRetentionHours)
    && parsedRetentionHours > 0)
{
    retentionHours = parsedRetentionHours;
}
var retention = TimeSpan.FromHours(retentionHours);

string GetSplitFileName(string storedName)
{
    // One split result per source image (slot #1): split/<storedName-noext>.jpg
    var name = Path.GetFileNameWithoutExtension(storedName);
    return $"{name}.jpg";
}

string GetSplit3FileName(string storedName)
{
    // One split3 result per source image (slot #1): split3/<storedName-noext>.jpg
    var name = Path.GetFileNameWithoutExtension(storedName);
    return $"{name}.jpg";
}

string MakeCompositeFileName()
{
    // e.g. 20260110-112233-123-<guid>.jpg
    var ts = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
    return $"{ts}-{Guid.NewGuid():N}.jpg";
}

string? GetCompositeAbsolutePath(CompositeHistoryItem it)
{
    if (it is null || string.IsNullOrWhiteSpace(it.Kind) || string.IsNullOrWhiteSpace(it.RelativePath))
    {
        return null;
    }

    var fileName = Path.GetFileName(it.RelativePath);
    if (string.IsNullOrWhiteSpace(fileName))
    {
        return null;
    }

    if (string.Equals(it.Kind, "split3", StringComparison.OrdinalIgnoreCase))
    {
        return Path.Combine(split3Dir, fileName);
    }

    if (string.Equals(it.Kind, "oknofix", StringComparison.OrdinalIgnoreCase))
    {
        return Path.Combine(oknoFixDir, fileName);
    }

    if (string.Equals(it.Kind, "oknoscale", StringComparison.OrdinalIgnoreCase))
    {
        return Path.Combine(oknoScaleDir, fileName);
    }

    if (string.Equals(it.Kind, "edit", StringComparison.OrdinalIgnoreCase))
    {
        return Path.Combine(editsDir, fileName);
    }

    return Path.Combine(splitDir, fileName);
}

async Task DeleteCompositesForStoredNameAsync(string storedName, CancellationToken ct)
{
    List<CompositeHistoryItem> removed = [];
    await compositesStore.UpdateAsync(items =>
    {
        removed = items
            .Where(x => x.Sources != null && x.Sources.Any(s => string.Equals(s, storedName, StringComparison.Ordinal)))
            .ToList();
        return items.Except(removed).ToList();
    }, ct);

    foreach (var it in removed)
    {
        DeleteCompositeFiles(it);
    }
}

void DeleteCompositeFiles(CompositeHistoryItem item)
{
    var path = GetCompositeAbsolutePath(item);
    if (path is not null) TryDeleteFile(path);

    if (string.Equals(item.Kind, "edit", StringComparison.OrdinalIgnoreCase))
    {
        var previewName = Path.GetFileName(item.PreviewRelativePath ?? item.RelativePath);
        if (!string.IsNullOrEmpty(previewName)) TryDeleteFile(Path.Combine(editsPreviewDir, previewName));
    }
}

async Task DeleteAllFilesForStoredNameAsync(string storedName, CancellationToken ct)
{
    // originals
    TryDeleteFile(Path.Combine(uploadDir, storedName));
    TryDeleteFile(Path.Combine(uploadOriginalDir, storedName));

    // preview
    TryDeleteFile(Path.Combine(previewDir, storedName));

    // legacy deterministic split outputs
    TryDeleteFile(Path.Combine(splitDir, GetSplitFileName(storedName)));
    TryDeleteFile(Path.Combine(split3Dir, GetSplit3FileName(storedName)));

    // composites created from this image
    await DeleteCompositesForStoredNameAsync(storedName, ct);

    // resized
    foreach (var w in resizeWidths)
    {
        TryDeleteFile(Path.Combine(resizedDir, w.ToString(), storedName));
    }
}

var migrate1260Lock = new SemaphoreSlim(1, 1);

async Task Migrate1260To1280Async(CancellationToken ct)
{
    // Old versions used resized/1260/<storedName>. New version uses resized/1280/<storedName>.
    // We migrate history.json and move files if present.
    await migrate1260Lock.WaitAsync(ct);
    try
    {
        await historyStore.UpdateIfChangedAsync(items =>
        {
            var changed = false;
            for (var i = 0; i < items.Count; i++)
            {
                var it = items[i];
                var resized = it.Resized;
                if (resized is null || resized.Count == 0)
                {
                    continue;
                }

                if (!resized.ContainsKey(1260) || resized.ContainsKey(1280))
                {
                    continue;
                }

                // Try moving file on disk
                var srcPath = Path.Combine(resizedDir, "1260", it.StoredName);
                var dstDir = Path.Combine(resizedDir, "1280");
                Directory.CreateDirectory(dstDir);
                var dstPath = Path.Combine(dstDir, it.StoredName);

                if (File.Exists(srcPath) && !File.Exists(dstPath))
                {
                    try
                    {
                        File.Move(srcPath, dstPath);
                    }
                    catch
                    {
                        try
                        {
                            File.Copy(srcPath, dstPath, overwrite: true);
                            File.Delete(srcPath);
                        }
                        catch
                        {
                            // ignore
                        }
                    }
                }

                if (!File.Exists(dstPath)) continue;
                changed = true;
                var newResized = new Dictionary<int, string>(resized);
                newResized.Remove(1260);
                newResized[1280] = $"resized/1280/{it.StoredName}";
                items[i] = it with { Resized = newResized };
            }
            return changed;
        }, ct);
    }
    finally
    {
        migrate1260Lock.Release();
    }
}

async Task PruneExpiredAsync(CancellationToken ct)
{
    // First, do a small legacy migration: old builds used width 1260, now it's 1280.
    // This keeps history + files consistent for existing installs.
    await Migrate1260To1280Async(ct);

    var cutoff = DateTimeOffset.UtcNow - retention;

    // 1) Prune upload history
    List<UploadHistoryItem> removedUploads = new();
    await historyStore.UpdateIfChangedAsync(items =>
    {
        removedUploads = items.Where(x => x.CreatedAt < cutoff).ToList();
        return items.RemoveAll(x => x.CreatedAt < cutoff) > 0;
    }, ct);

    foreach (var it in removedUploads)
    {
        try { await DeleteAllFilesForStoredNameAsync(it.StoredName, ct); } catch { /* ignore */ }
    }

    // 2) Prune composites (Split/Split3 outputs)
    List<CompositeHistoryItem> removedComposites = new();
    await compositesStore.UpdateIfChangedAsync(items =>
    {
        removedComposites = items.Where(x => x.CreatedAt < cutoff).ToList();
        return items.RemoveAll(x => x.CreatedAt < cutoff) > 0;
    }, ct);

    foreach (var it in removedComposites)
    {
        DeleteCompositeFiles(it);
    }
}

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

var forwardedHeadersOptions = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
};
forwardedHeadersOptions.KnownIPNetworks.Clear();
#pragma warning disable ASPDEPR005
forwardedHeadersOptions.KnownNetworks.Clear();
#pragma warning restore ASPDEPR005
forwardedHeadersOptions.KnownProxies.Clear();
forwardedHeadersOptions.KnownProxies.Add(IPAddress.Parse("127.0.0.1"));
forwardedHeadersOptions.KnownProxies.Add(IPAddress.Parse("::1"));
app.UseForwardedHeaders(forwardedHeadersOptions);

// Web UI (static files)
if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}
app.UseRouting();
app.UseRateLimiter();
app.UseJmakaAccessControl(accessControl);
app.UseDefaultFiles();
app.UseStaticFiles();

// Serve runtime files (resized/original uploads)
// We overwrite these files in-place (crop, regenerate preview, recreate resized), so disable caching.
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(resizedDir),
    RequestPath = "/resized",
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers["Cache-Control"] = "no-store";
        ctx.Context.Response.Headers["Pragma"] = "no-cache";
        ctx.Context.Response.Headers["Expires"] = "0";
    }
});
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(uploadDir),
    RequestPath = "/upload",
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers["Cache-Control"] = "no-store";
        ctx.Context.Response.Headers["Pragma"] = "no-cache";
        ctx.Context.Response.Headers["Expires"] = "0";
    }
});
app.UseStaticFiles(new StaticFileOptions
{
    // Older rows may only have a working copy until the first crop.
    FileProvider = new CompositeFileProvider(new PhysicalFileProvider(uploadOriginalDir), new PhysicalFileProvider(uploadDir)),
    RequestPath = "/upload-original",
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers["Cache-Control"] = "no-store";
        ctx.Context.Response.Headers["Pragma"] = "no-cache";
        ctx.Context.Response.Headers["Expires"] = "0";
    }
});
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(videoDir),
    RequestPath = "/video",
    ContentTypeProvider = new FileExtensionContentTypeProvider(
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [".mp4"] = "video/mp4" }),
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers["Cache-Control"] = "no-store";
        ctx.Context.Response.Headers["Pragma"] = "no-cache";
        ctx.Context.Response.Headers["Expires"] = "0";
    }
});
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(previewDir),
    RequestPath = "/preview",
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers["Cache-Control"] = "no-store";
        ctx.Context.Response.Headers["Pragma"] = "no-cache";
        ctx.Context.Response.Headers["Expires"] = "0";
    }
});
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(splitDir),
    RequestPath = "/split",
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers["Cache-Control"] = "no-store";
        ctx.Context.Response.Headers["Pragma"] = "no-cache";
        ctx.Context.Response.Headers["Expires"] = "0";
    }
});
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(split3Dir),
    RequestPath = "/split3",
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers["Cache-Control"] = "no-store";
        ctx.Context.Response.Headers["Pragma"] = "no-cache";
        ctx.Context.Response.Headers["Expires"] = "0";
    }
});
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(oknoFixDir),
    RequestPath = "/oknofix",
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers["Cache-Control"] = "no-store";
        ctx.Context.Response.Headers["Pragma"] = "no-cache";
        ctx.Context.Response.Headers["Expires"] = "0";
    }
});
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(oknoScaleDir),
    RequestPath = "/oknoscale",
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers["Cache-Control"] = "no-store";
        ctx.Context.Response.Headers["Pragma"] = "no-cache";
        ctx.Context.Response.Headers["Expires"] = "0";
    }
});
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(editsDir),
    RequestPath = "/edits",
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers["Cache-Control"] = "no-store";
        ctx.Context.Response.Headers["Pragma"] = "no-cache";
        ctx.Context.Response.Headers["Expires"] = "0";
    }
});
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(editsPreviewDir),
    RequestPath = "/edits-preview",
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers["Cache-Control"] = "no-store";
        ctx.Context.Response.Headers["Pragma"] = "no-cache";
        ctx.Context.Response.Headers["Expires"] = "0";
    }
});
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(videoOutDir),
    RequestPath = "/video-out",
    ContentTypeProvider = new FileExtensionContentTypeProvider(
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".mp4"] = "video/mp4"
        }),
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers["Cache-Control"] = "no-store";
        ctx.Context.Response.Headers["Pragma"] = "no-cache";
        ctx.Context.Response.Headers["Expires"] = "0";
    }
});
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(videoOverlayDir),
    RequestPath = "/video-overlays",
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers["Cache-Control"] = "no-store";
        ctx.Context.Response.Headers["Pragma"] = "no-cache";
        ctx.Context.Response.Headers["Expires"] = "0";
    }
});

app.UseAntiforgery();
app.MapRazorPages();

// PNG-шаблон для OknoFix (готовая карточка с рамкой/тенью)
var oknoFixOverlayPath = Path.Combine(app.Environment.ContentRootPath, "wwwroot", "jmaka-template-oknofix-001.png");

// Version API endpoint
app.MapGet("/api/version", () =>
{
    var version = HealthEndpoints.GetAppVersion();
    return Results.Ok(new { version });
});

app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));

app.MapGet("/health/ready", async Task<IResult> (CancellationToken ct) =>
{
    var failures = new List<string>();
    foreach (var path in new[] { uploadDir, resizedDir, videoDir, videoOutDir, dataDir })
    {
        try
        {
            var probe = Path.Combine(path, $".ready-{Guid.NewGuid():N}.tmp");
            await File.WriteAllTextAsync(probe, "ready", ct);
            File.Delete(probe);
        }
        catch { failures.Add($"storage:{Path.GetFileName(path)}"); }
    }
    try
    {
        _ = await historyStore.ReadAsync(ct);
        _ = await compositesStore.ReadAsync(ct);
        _ = await videoHistoryStore.ReadAsync(ct);
        _ = await overlayNamesStore.ReadAsync(ct);
    }
    catch { failures.Add("json-store"); }
    if (!File.Exists(oknoFixOverlayPath)) failures.Add("oknofix-template");
    if (!MediaTools.HasCommand("ffmpeg") || !MediaTools.HasCommand("ffprobe")) failures.Add("ffmpeg");
    return HealthEndpoints.CreateReadyResult(failures);
});

app.MapGet("/favicon.ico", () => Results.NoContent());

// --- History & composites endpoints ---
// RU: Эти эндпоинты отдают историю загрузок и историю составных изображений.
// EN: These endpoints return upload history and composite (Split/Split3/Okno*) history.
app.MapGet("/history", async Task<IResult> (CancellationToken ct) =>
{
    await PruneExpiredAsync(ct);
    var items = await historyStore.ReadAsync(ct);
    return Results.Ok(items.OrderByDescending(x => x.CreatedAt).Take(200));
});

app.MapGet("/composites", async Task<IResult> (CancellationToken ct) =>
{
    await PruneExpiredAsync(ct);
    var items = await compositesStore.ReadAsync(ct);
    return Results.Ok(items.OrderByDescending(x => x.CreatedAt).Take(200));
});

app.MapPost("/delete-composite", async Task<IResult> (CompositeDeleteRequest req, CancellationToken ct) =>
{
    await PruneExpiredAsync(ct);

    if (string.IsNullOrWhiteSpace(req.RelativePath))
    {
        return Results.BadRequest(new { error = "relativePath is required" });
    }

    // Нормализуем путь (слеэши) и работаем по имени файла.
    var rel = req.RelativePath.Replace('\\', '/');
    var fileName = Path.GetFileName(rel);
    if (string.IsNullOrWhiteSpace(fileName))
    {
        return Results.BadRequest(new { error = "invalid relativePath" });
    }

    var items = await compositesStore.ReadAsync(ct);
    if (items.Count == 0)
    {
        return Results.NotFound(new { error = "not found" });
    }

    // Ищем по точному относительному пути или по имени файла на всякий случай.
    var toRemove = items.FirstOrDefault(x =>
        x != null &&
        (
            string.Equals(x.RelativePath.Replace('\\', '/'), rel, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Path.GetFileName(x.RelativePath), fileName, StringComparison.OrdinalIgnoreCase)
        ));

    if (toRemove is null)
    {
        return Results.NotFound(new { error = "not found" });
    }

    await compositesStore.UpdateAsync(current => current
        .Where(x => !string.Equals(x.RelativePath.Replace('\\', '/'), toRemove.RelativePath.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
        .ToList(), ct);

    DeleteCompositeFiles(toRemove);
    return Results.Ok(new { ok = true, relativePath = toRemove.RelativePath });
})
.DisableAntiforgery()
.Accepts<CompositeDeleteRequest>("application/json")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status400BadRequest)
.Produces(StatusCodes.Status404NotFound);

// Crop, resize и удаление меняют несколько файлов одной записи. Число блокировок не растёт с историей.
var imageWriteGates = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
async ValueTask<object?> SerializeImageWriteAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
{
    var name = context.Arguments[0] switch
    {
        CropRequest crop => crop.StoredName,
        ResizeRequest resize => resize.StoredName,
        DeleteRequest delete => delete.StoredName,
        string id => id,
        _ => null
    };
    if (string.IsNullOrEmpty(name)) return await next(context);
    var index = (uint)StringComparer.OrdinalIgnoreCase.GetHashCode(name) % (uint)imageWriteGates.Length;
    var gate = imageWriteGates[index];
    await gate.WaitAsync(context.HttpContext.RequestAborted);
    try { return await next(context); }
    finally { gate.Release(); }
}

app.MapPost("/delete", async Task<IResult> (DeleteRequest req, CancellationToken ct) =>
{
    await PruneExpiredAsync(ct);
    if (string.IsNullOrWhiteSpace(req.StoredName))
    {
        return Results.BadRequest(new { error = "storedName is required" });
    }

    // Защита от path traversal
    var storedName = Path.GetFileName(req.StoredName);
    if (!string.Equals(storedName, req.StoredName, StringComparison.Ordinal))
    {
        return Results.BadRequest(new { error = "invalid storedName" });
    }

    var removed = await RemoveHistoryEntryAsync(historyStore, storedName, ct);
    if (!removed)
    {
        return Results.NotFound(new { error = "not found" });
    }

    // Delete all related files
    await DeleteAllFilesForStoredNameAsync(storedName, CancellationToken.None);

    return Results.Ok(new { ok = true, storedName });
})
.AddEndpointFilter(SerializeImageWriteAsync)
.DisableAntiforgery()
.Accepts<DeleteRequest>("application/json")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status400BadRequest)
.Produces(StatusCodes.Status404NotFound);

IResult HeifUnavailable(Exception error)
{
    app.Logger.LogError(error, "Unable to load the native HEIF decoder");
    return Results.Json(new { code = "heif_unavailable", error = "AVIF/HEIC decoder unavailable" },
        statusCode: StatusCodes.Status503ServiceUnavailable);
}

// --- Upload endpoint ---
// RU: Принимает multipart/form-data, сохраняет оригиналы и миниатюры, пишет запись в history.json.
// EN: Accepts multipart/form-data, stores originals/thumbnails and appends to history.json.
app.MapPost("/upload", async Task<IResult> (HttpRequest request, ImagePipelineService imagePipeline, CancellationToken ct) =>
{
    await PruneExpiredAsync(ct);

    IFormCollection form;
    try
    {
        form = await request.ReadFormAsync(ct);
    }
    catch
    {
        return Results.BadRequest(new { error = "invalid multipart form" });
    }

    var files = form.Files;
    if (files is null || files.Count == 0)
    {
        return Results.BadRequest(new { error = "file is required" });
    }

    if (files.Count > 15)
    {
        return Results.BadRequest(new { error = "too many files (max 15)" });
    }

    if (files.Any(f => f.Length <= 0 || f.Length > MaxUploadBytes))
    {
        return Results.BadRequest(new { error = $"empty or oversized file (max {MaxUploadBytes} bytes)" });
    }

    var results = new List<UploadHistoryItem>(files.Count);
    var outputs = new List<string>();
    try
    {
        foreach (var file in files)
        {
            var storedName = $"{Guid.NewGuid():N}.jpg";
            var original = Path.Combine(uploadDir, storedName);
            var source = Path.Combine(uploadOriginalDir, storedName);
            var preview = Path.Combine(previewDir, storedName);
            var temp = Path.Combine(dataDir, $"{Guid.NewGuid():N}.upload.image");
            Size size;
            try
            {
                await using (var stream = File.Create(temp))
                {
                    await file.CopyToAsync(stream, ct);
                }
                outputs.AddRange([original, source, preview]);
                size = await imagePipeline.ConvertToJpegSrgbAsync(temp, original, ct);
            }
            finally
            {
                TryDeleteFile(temp);
            }

            File.Copy(original, source);
            await CreatePreviewImageAsync(original, preview, PreviewWidthPx, imagePipeline, ct);
            results.Add(new UploadHistoryItem(
                storedName, Path.GetFileName(file.FileName), DateTimeOffset.UtcNow, new FileInfo(original).Length,
                $"upload/{storedName}", $"preview/{storedName}", size.Width, size.Height, new(), false));
        }

        // Одна запись в историю на всю пачку. До публикации файлы принадлежат запросу.
        await historyStore.UpdateAsync(items =>
        {
            items.AddRange(results);
            return items;
        }, ct);
        outputs.Clear();
        return Results.Ok(results);
    }
    catch (Exception ex) when (HeifImageDecoder.IsUnavailable(ex))
    {
        return HeifUnavailable(ex);
    }
    catch (Exception ex) when (ex is UnknownImageFormatException or InvalidImageContentException or InvalidDataException or NotSupportedException)
    {
        return Results.BadRequest(new { code = "invalid_image", error = "unsupported image or image limits exceeded" });
    }
    finally
    {
        foreach (var path in outputs) TryDeleteFile(path);
    }
})
.DisableAntiforgery()
.Accepts<IFormFileCollection>("multipart/form-data")
.RequireRateLimiting("media")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status503ServiceUnavailable)
.Produces(StatusCodes.Status400BadRequest);

// --- Video upload endpoint ---
app.MapPost("/upload-video", async Task<IResult> (HttpRequest request, IUploadNormalizeQueue normalizeQueue, CancellationToken ct) =>
{
    await PruneExpiredAsync(ct);

    IFormCollection form;
    try
    {
        form = await request.ReadFormAsync(ct);
    }
    catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
    {
        return Results.BadRequest(new { error = $"file is too large (max {Math.Round(MaxVideoUploadBytes / 1024d / 1024d)} MB)" });
    }
    catch
    {
        return Results.BadRequest(new { error = "invalid multipart form" });
    }

    var file = form.Files.FirstOrDefault();
    if (file is null || file.Length == 0)
    {
        return Results.BadRequest(new { error = "file is required" });
    }

    if (file.Length > MaxVideoUploadBytes)
    {
        return Results.BadRequest(new { error = "file is too large" });
    }

    if (!MediaTools.HasCommand("ffmpeg") || !MediaTools.HasCommand("ffprobe"))
    {
        return Results.BadRequest(new { error = "ffmpeg/ffprobe not found on server" });
    }

    var uploadExt = SanitizeExtension(Path.GetExtension(file.FileName));
    if (string.IsNullOrWhiteSpace(uploadExt))
    {
        uploadExt = ".bin";
    }

    // Upload first, then normalize in background with pollable progress.
    var uploadTempName = $"{Guid.NewGuid():N}.upload{uploadExt}";
    var uploadTempPath = Path.Combine(dataDir, uploadTempName);
    var storedName = $"{Guid.NewGuid():N}.mp4";
    var absolutePath = Path.Combine(videoDir, storedName);
    try
    {
        await using (var stream = File.Create(uploadTempPath))
        {
            await file.CopyToAsync(stream, ct);
        }
        var duration = await MediaTools.GetDurationAsync(uploadTempPath, ct);
        var normalizeJob = normalizeQueue.Enqueue(file.FileName, uploadTempPath, storedName, absolutePath, duration);
        if (normalizeJob is null)
        {
            TryDeleteFile(uploadTempPath);
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }

        return Results.Accepted($"{request.PathBase}/video/upload-jobs/{normalizeJob.JobId}", new
        {
            jobId = normalizeJob.JobId,
            status = normalizeJob.Status,
            createdAt = normalizeJob.CreatedAtUtc
        });
    }
    catch
    {
        TryDeleteFile(uploadTempPath);
        throw;
    }
})
.DisableAntiforgery()
.Accepts<IFormFile>("multipart/form-data")
.RequireRateLimiting("media")
.Produces(StatusCodes.Status202Accepted)
.Produces(StatusCodes.Status400BadRequest);

// --- Video overlay templates ---
app.MapGet("/video-overlay-templates", async Task<IResult> (CancellationToken ct) =>
{
    var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".png", ".webp", ".jpg", ".jpeg" };
    var names = await overlayNamesStore.ReadAsync(ct);
    var items = Directory.EnumerateFiles(videoOverlayDir, "*.*", SearchOption.TopDirectoryOnly)
        .Where(path => allowed.Contains(Path.GetExtension(path)))
        .Select(path =>
        {
            var info = new FileInfo(path);
            var fileName = info.Name;
            var displayName = names.TryGetValue(fileName, out var customName) && !string.IsNullOrWhiteSpace(customName)
                ? customName
                : Path.GetFileNameWithoutExtension(fileName);
            return new
            {
                fileName,
                displayName,
                relativePath = $"video-overlays/{fileName}",
                createdAt = new DateTimeOffset(info.CreationTimeUtc, TimeSpan.Zero),
                size = info.Length
            };
        })
        .OrderByDescending(x => x.createdAt)
        .ToArray();
    return Results.Ok(items);
})
.Produces(StatusCodes.Status200OK);

app.MapPost("/upload-video-overlay-template", async Task<IResult> (HttpRequest request, ImagePipelineService imagePipeline, CancellationToken ct) =>
{
    IFormCollection form;
    try
    {
        form = await request.ReadFormAsync(ct);
    }
    catch
    {
        return Results.BadRequest(new { error = "invalid multipart form" });
    }

    var file = form.Files.FirstOrDefault();
    if (file is null || file.Length == 0)
    {
        return Results.BadRequest(new { error = "file is required" });
    }

    if (file.Length > MaxUploadBytes)
    {
        return Results.BadRequest(new { error = "file is too large" });
    }

    var ext = SanitizeExtension(Path.GetExtension(file.FileName)).ToLowerInvariant();
    var convert = HeifImageDecoder.IsExtension(ext);
    if (!convert && ext is not (".png" or ".webp" or ".jpg" or ".jpeg"))
    {
        return Results.BadRequest(new { code = "invalid_image", error = "supported formats: PNG, WebP, JPEG, AVIF, HEIC, HEIF" });
    }

    var storedName = $"{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}{(convert ? ".png" : ext)}";
    var absolutePath = Path.Combine(videoOverlayDir, storedName);
    var temp = Path.Combine(dataDir, $"{Guid.NewGuid():N}.upload{ext}");
    var baseDisplayName = Path.GetFileNameWithoutExtension(file.FileName);
    var displayName = string.IsNullOrWhiteSpace(baseDisplayName) ? Path.GetFileNameWithoutExtension(storedName) : baseDisplayName.Trim();
    try
    {
        await using (var stream = File.Create(temp))
        {
            await file.CopyToAsync(stream, ct);
        }
        await imagePipeline.PrepareOverlayAsync(temp, ext, ct);
        File.Move(temp, absolutePath);
        try
        {
            await overlayNamesStore.UpdateAsync(current =>
            {
                current[storedName] = displayName;
                return current;
            }, ct);
        }
        catch
        {
            TryDeleteFile(absolutePath);
            throw;
        }
    }
    catch (Exception ex) when (HeifImageDecoder.IsUnavailable(ex))
    {
        return HeifUnavailable(ex);
    }
    catch (Exception ex) when (ex is UnknownImageFormatException or InvalidImageContentException or InvalidDataException or NotSupportedException)
    {
        return Results.BadRequest(new { code = "invalid_image", error = "invalid overlay image" });
    }
    finally
    {
        TryDeleteFile(temp);
    }

    return Results.Ok(new
    {
        fileName = storedName,
        displayName,
        relativePath = $"video-overlays/{storedName}",
        originalName = file.FileName,
        size = new FileInfo(absolutePath).Length,
        createdAt = DateTimeOffset.UtcNow
    });
})
.DisableAntiforgery()
.Accepts<IFormFile>("multipart/form-data")
.RequireRateLimiting("media")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status503ServiceUnavailable)
.Produces(StatusCodes.Status400BadRequest);

app.MapPost("/video-overlay-templates/{fileName}/rename", async Task<IResult> (string fileName, OverlayRenameRequest req, CancellationToken ct) =>
{
    if (req is null || string.IsNullOrWhiteSpace(req.DisplayName))
    {
        return Results.BadRequest(new { error = "displayName is required" });
    }

    var safeFileName = Path.GetFileName(fileName);
    if (!string.Equals(safeFileName, fileName, StringComparison.Ordinal))
    {
        return Results.BadRequest(new { error = "invalid fileName" });
    }

    var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".png", ".webp", ".jpg", ".jpeg" };
    var ext = Path.GetExtension(safeFileName);
    if (string.IsNullOrWhiteSpace(ext) || !allowed.Contains(ext))
    {
        return Results.BadRequest(new { error = "invalid overlay file type" });
    }

    var absolutePath = Path.Combine(videoOverlayDir, safeFileName);
    if (!File.Exists(absolutePath))
    {
        return Results.NotFound(new { error = "overlay not found" });
    }

    var displayName = req.DisplayName.Trim();
    if (displayName.Length > 80)
    {
        displayName = displayName[..80];
    }

    await overlayNamesStore.UpdateAsync(names =>
    {
        names[safeFileName] = displayName;
        return names;
    }, ct);

    return Results.Ok(new
    {
        fileName = safeFileName,
        displayName,
        relativePath = $"video-overlays/{safeFileName}"
    });
})
.DisableAntiforgery()
.Accepts<OverlayRenameRequest>("application/json")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status400BadRequest)
.Produces(StatusCodes.Status404NotFound);

app.MapDelete("/video-overlay-templates/{fileName}", async Task<IResult> (string fileName, IFfmpegJobQueue queue, CancellationToken ct) =>
{
    var safeFileName = Path.GetFileName(fileName);
    if (!string.Equals(safeFileName, fileName, StringComparison.Ordinal))
    {
        return Results.BadRequest(new { error = "invalid fileName" });
    }

    var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".png", ".webp", ".jpg", ".jpeg" };
    var ext = Path.GetExtension(safeFileName);
    if (string.IsNullOrWhiteSpace(ext) || !allowed.Contains(ext))
    {
        return Results.BadRequest(new { error = "invalid overlay file type" });
    }

    var absolutePath = Path.Combine(videoOverlayDir, safeFileName);
    lock (MediaTools.VideoFileGate)
    {
        if (!File.Exists(absolutePath))
            return Results.NotFound(new { error = "overlay not found" });
        if (queue.IsPathInUse(absolutePath))
            return Results.Conflict(new { code = "video_in_use", error = "overlay is in use" });
        try { File.Delete(absolutePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Results.Conflict(new { code = "video_file_locked", error = "overlay is locked" });
        }
    }

    await overlayNamesStore.UpdateAsync(names =>
    {
        names.Remove(safeFileName);
        return names;
    }, ct);

    return Results.Ok(new { deleted = true, fileName = safeFileName });
})
.DisableAntiforgery()
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status400BadRequest)
.Produces(StatusCodes.Status409Conflict)
.Produces(StatusCodes.Status404NotFound);

// --- Image edit endpoints ---
app.MapGet("/images", async Task<IResult> (CancellationToken ct) =>
{
    await PruneExpiredAsync(ct);
    var history = await historyStore.ReadAsync(ct);
    var composites = await compositesStore.ReadAsync(ct);

    var items = new List<object>();
    foreach (var it in history)
    {
        items.Add(new
        {
            id = it.StoredName,
            name = it.OriginalName,
            type = "original",
            storedName = it.StoredName,
            url = it.OriginalRelativePath,
            previewUrl = it.PreviewRelativePath ?? it.OriginalRelativePath,
            thumbnailUrl = it.PreviewRelativePath ?? it.OriginalRelativePath,
            createdAt = it.CreatedAt
        });
    }

    foreach (var it in composites.Where(x => string.Equals(x.Kind, "edit", StringComparison.OrdinalIgnoreCase)))
    {
        var fileName = Path.GetFileName(it.RelativePath);
        items.Add(new
        {
            id = fileName,
            name = fileName,
            type = "saved",
            url = it.RelativePath,
            previewUrl = it.PreviewRelativePath ?? it.RelativePath,
            thumbnailUrl = it.PreviewRelativePath ?? it.RelativePath,
            createdAt = it.CreatedAt,
            editParams = it.EditParams
        });
    }

    return Results.Ok(items);
})
.DisableAntiforgery()
.Produces(StatusCodes.Status200OK);

app.MapPost("/images/{id}/render", async Task<IResult> (string id, ImageEditParams req, ImagePipelineService imagePipeline, CancellationToken ct) =>
{
    if (!req.HasValidSliderValues()) return Results.BadRequest(new { error = "invalid adjustment value" });
    await PruneExpiredAsync(ct);
    var sourceInfo = await ResolveImageEditSourceAsync(id, ct);
    if (sourceInfo is null)
    {
        return Results.NotFound(new { error = "image not found" });
    }

    var fileName = $"{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.jpg";
    var outAbsolutePath = Path.Combine(editsPreviewDir, fileName);
    var relPath = $"edits-preview/{fileName}";

    var resolved = sourceInfo.Value;
    using var image = await imagePipeline.LoadImageAsync(resolved.AbsolutePath, ct);
    imagePipeline.ApplyAdjustments(image, EnsureEditParams(req));
    await imagePipeline.SaveCanonicalJpegAtomicAsync(image, outAbsolutePath, resolved.AbsolutePath, ct);

    return Results.Ok(new { ok = true, relativePath = relPath });
})
.DisableAntiforgery()
.Accepts<ImageEditParams>("application/json")
.RequireRateLimiting("media-interactive")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status400BadRequest)
.Produces(StatusCodes.Status404NotFound);

app.MapPost("/images/{id}/save-edit", async Task<IResult> (string id, ImageEditParams req, ImagePipelineService imagePipeline, CancellationToken ct) =>
{
    if (!req.HasValidSliderValues()) return Results.BadRequest(new { error = "invalid adjustment value" });
    await PruneExpiredAsync(ct);
    var sourceInfo = await ResolveImageEditSourceAsync(id, ct);
    if (sourceInfo is null)
    {
        return Results.NotFound(new { error = "image not found" });
    }

    var resolved = sourceInfo.Value;
    using var image = await imagePipeline.LoadImageAsync(resolved.AbsolutePath, ct);
    var normalized = EnsureEditParams(req);
    imagePipeline.ApplyAdjustments(image, normalized);
    return await SaveCompositeAsync(image, "edit", resolved.Sources, imagePipeline, ct, normalized);
})
.DisableAntiforgery()
.Accepts<ImageEditParams>("application/json")
.RequireRateLimiting("media-interactive")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status400BadRequest)
.Produces(StatusCodes.Status404NotFound);

app.MapDelete("/images/{id}", async Task<IResult> (string id, CancellationToken ct) =>
{
    await PruneExpiredAsync(ct);

    var storedName = Path.GetFileName(id);
    if (string.Equals(storedName, id, StringComparison.Ordinal))
    {
        var removed = await RemoveHistoryEntryAsync(historyStore, storedName, ct);
        if (removed)
        {
            await DeleteAllFilesForStoredNameAsync(storedName, CancellationToken.None);
            return Results.Ok(new { ok = true });
        }
    }

    CompositeHistoryItem? edit = null;
    await compositesStore.UpdateIfChangedAsync(items =>
    {
        edit = items.FirstOrDefault(x => string.Equals(x.Kind, "edit", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetFileName(x.RelativePath), id, StringComparison.Ordinal));
        return edit is not null && items.Remove(edit);
    }, ct);
    if (edit is not null)
    {
        DeleteCompositeFiles(edit);
        return Results.Ok(new { ok = true });
    }

    return Results.NotFound(new { error = "image not found" });
})
.AddEndpointFilter(SerializeImageWriteAsync)
.DisableAntiforgery()
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status404NotFound);

// --- Resize endpoint ---
// RU: Строит или возвращает кешированный ресайз по фиксированной ширине (1280/1920/2440).
// EN: Builds or returns a cached resized copy for fixed widths (1280/1920/2440).
app.MapPost("/resize", async Task<IResult> (ResizeRequest req, ImagePipelineService imagePipeline, CancellationToken ct) =>
{
    await PruneExpiredAsync(ct);
    if (req.Width <= 0)
    {
        return Results.BadRequest(new { error = "width must be > 0" });
    }

    if (!resizeWidths.Contains(req.Width))
    {
        return Results.BadRequest(new { error = "unsupported width" });
    }

    if (string.IsNullOrWhiteSpace(req.StoredName))
    {
        return Results.BadRequest(new { error = "storedName is required" });
    }

    // Защита от path traversal
    var storedName = Path.GetFileName(req.StoredName);
    if (!string.Equals(storedName, req.StoredName, StringComparison.Ordinal))
    {
        return Results.BadRequest(new { error = "invalid storedName" });
    }

    var originalAbsolutePath = Path.Combine(uploadDir, storedName);
    if (!File.Exists(originalAbsolutePath))
    {
        return Results.NotFound(new { error = "original file not found" });
    }

    // Проверим, что это изображение
    var info = await TryGetImageInfoAsync(originalAbsolutePath, ct);
    if (info.Width <= 0 || info.Height <= 0)
    {
        return Results.BadRequest(new { error = "file is not a supported image" });
    }

    var height = Math.Round(info.Height * (req.Width / (double)info.Width));
    if (height > ImageValidationLimits.Default.MaxHeight || height * req.Width > ImageValidationLimits.Default.MaxPixels)
    {
        return Results.BadRequest(new { error = "resized image exceeds image limits" });
    }

    var outDir = Path.Combine(resizedDir, req.Width.ToString());
    Directory.CreateDirectory(outDir);

    var outPath = Path.Combine(outDir, storedName);
    var relPath = $"resized/{req.Width}/{storedName}";

    // Если уже есть — просто вернём ссылку и обновим историю (идемпотентно)
    if (File.Exists(outPath))
    {
        await UpsertResizedInHistoryAsync(historyStore, storedName, req.Width, relPath, ct);
        return Results.Ok(new { width = req.Width, relativePath = relPath });
    }

    // Ресайз
    await CreateResizedImageAsync(originalAbsolutePath, outPath, req.Width, imagePipeline, ct);
    await UpsertResizedInHistoryAsync(historyStore, storedName, req.Width, relPath, CancellationToken.None);

    return Results.Ok(new { width = req.Width, relativePath = relPath });
})
.AddEndpointFilter(SerializeImageWriteAsync)
.DisableAntiforgery()
.Accepts<ResizeRequest>("application/json")
.RequireRateLimiting("media")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status400BadRequest)
.Produces(StatusCodes.Status404NotFound);

// Split и Split3 используют один и тот же исходник и систему координат каждой панели.
app.MapPost("/split", (SplitRequest req, ImagePipelineService pipeline, CancellationToken ct) =>
    CreateSplitAsync([(req.StoredNameA, req.A), (req.StoredNameB, req.B)], pipeline, ct))
.DisableAntiforgery()
.Accepts<SplitRequest>("application/json")
.RequireRateLimiting("media")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status400BadRequest);

app.MapPost("/split3", (Split3Request req, ImagePipelineService pipeline, CancellationToken ct) =>
    CreateSplitAsync([(req.StoredNameA, req.A), (req.StoredNameB, req.B), (req.StoredNameC, req.C)], pipeline, ct))
.DisableAntiforgery()
.Accepts<Split3Request>("application/json")
.RequireRateLimiting("media")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status400BadRequest);

async Task<IResult> CreateSplitAsync(
    (string Name, SplitViewRect View)[] panels, ImagePipelineService pipeline, CancellationToken ct)
{
    await PruneExpiredAsync(ct);
    const int width = 1280, height = 720, divider = 7;
    var usable = width - divider * (panels.Length - 1);
    var left = 0;
    using var output = new Image<SixLabors.ImageSharp.PixelFormats.Rgb24>(width, height, Color.White);
    for (var i = 0; i < panels.Length; i++)
    {
        var (name, view) = panels[i];
        if (string.IsNullOrWhiteSpace(name) || Path.GetFileName(name) != name)
        {
            return Results.BadRequest(new { error = "invalid storedName" });
        }
        // Нечётный остаток ширины получает последняя панель (636 + 7 + 637).
        var panelWidth = i == panels.Length - 1 ? width - left : usable / panels.Length;
        if (view?.MapToPanel(panelWidth, height) is not { } target)
        {
            return Results.BadRequest(new { error = "invalid panel geometry" });
        }

        var source = Path.Combine(uploadOriginalDir, name);
        if (!File.Exists(source)) source = Path.Combine(uploadDir, name);
        if (!File.Exists(source)) return Results.BadRequest(new { error = "original file not found" });

        using var img = await Image.LoadAsync<SixLabors.ImageSharp.PixelFormats.Rgb24>(source, ct);
        // Ограничиваем буфер размером панели, даже если пользователь сильно приблизил фото.
        img.Mutate(p => p.Resize(new ResizeOptions
        {
            Mode = ResizeMode.Manual,
            Size = new Size(panelWidth, height),
            TargetRectangle = target,
            PadColor = Color.Black
        }));
        output.Mutate(p => p.DrawImage(img, new Point(left, 0), 1f));
        left += panelWidth + divider;
    }

    var kind = panels.Length == 2 ? "split" : "split3";
    return await SaveCompositeAsync(output, kind, panels.Select(p => p.Name).ToArray(), pipeline, ct);
}

// --- Crop endpoint ---
// Поворот и рамка применяются к неизменяемому исходнику. Перестраиваем только производные размеры и превью.
app.MapPost("/crop", async Task<IResult> (CropRequest req, ImagePipelineService imagePipeline, CancellationToken ct) =>
{
    await PruneExpiredAsync(ct);
    if (string.IsNullOrWhiteSpace(req.StoredName))
    {
        return Results.BadRequest(new { error = "storedName is required" });
    }

    // Защита от path traversal
    var storedName = Path.GetFileName(req.StoredName);
    if (!string.Equals(storedName, req.StoredName, StringComparison.Ordinal))
    {
        return Results.BadRequest(new { error = "invalid storedName" });
    }

    if (req.Width <= 0 || req.Height <= 0)
    {
        return Results.BadRequest(new { error = "invalid crop size" });
    }

    if (req.RotateDeg is not (0 or 90 or 180 or 270))
    {
        return Results.BadRequest(new { error = "rotateDeg must be 0, 90, 180 or 270" });
    }

    var outAbsolutePath = Path.Combine(uploadDir, storedName);
    if (!File.Exists(outAbsolutePath))
    {
        return Results.NotFound(new { error = "original file not found" });
    }

    // Всегда пытаемся резать от неизменённого исходника (upload-original/...).
    // Для старых записей (до введения upload-original) создаём эту копию перед тем, как перезаписать upload/.
    var sourceAbsolutePath = Path.Combine(uploadOriginalDir, storedName);
    if (!File.Exists(sourceAbsolutePath))
    {
        try
        {
            // This preserves the pre-crop state for legacy items.
            CopyImageAtomic(outAbsolutePath, sourceAbsolutePath, overwrite: false);
        }
        catch (IOException) when (File.Exists(sourceAbsolutePath))
        {
            // A concurrent request already preserved the original.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Results.Problem("Unable to preserve original image.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    // Загружаем изображение
    Image image;
    await using (var input = new FileStream(sourceAbsolutePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
    {
        image = await Image.LoadAsync(input, ct);
    }

    using (image)
    {
        // Координаты рамки относятся к повёрнутому изображению в окне Crop.
        if (req.RotateDeg != 0)
        {
            image.Mutate(ctx => ctx.Rotate(req.RotateDeg));
        }

        var imgW = image.Width;
        var imgH = image.Height;
        if (imgW <= 0 || imgH <= 0)
        {
            return Results.BadRequest(new { error = "invalid image" });
        }

        // Клэмпим прямоугольник в границы
        var x = Math.Clamp(req.X, 0, imgW - 1);
        var y = Math.Clamp(req.Y, 0, imgH - 1);
        var w = Math.Clamp(req.Width, 1, imgW - x);
        var h = Math.Clamp(req.Height, 1, imgH - y);

        image.Mutate(ctx => ctx.Crop(new Rectangle(x, y, w, h)));

        // Сохраняем результат в upload/<storedName> (атомарно)
        await imagePipeline.SaveCanonicalJpegAtomicAsync(image, outAbsolutePath, "crop", ct);

        // После замены JPEG доводим публикацию до конца даже при закрытии вкладки.
        var previewAbsolutePath = Path.Combine(previewDir, storedName);
        await CreatePreviewImageAsync(outAbsolutePath, previewAbsolutePath, PreviewWidthPx, imagePipeline, CancellationToken.None);

        // Удаляем все ресайзы, т.к. они больше не соответствуют новому оригиналу
        foreach (var rw in resizeWidths)
        {
            TryDeleteFile(Path.Combine(resizedDir, rw.ToString(), storedName));
        }

        // Обновляем историю: размеры и сброс resized
        await UpdateHistoryAfterCropAsync(historyStore, storedName, w, h, new FileInfo(outAbsolutePath).Length, CancellationToken.None);

        return Results.Ok(new
        {
            ok = true,
            storedName,
            imageWidth = w,
            imageHeight = h,
            previewRelativePath = $"preview/{storedName}",
            originalRelativePath = $"upload/{storedName}",
            originalSourceRelativePath = $"upload-original/{storedName}"
        });
    }
})
.AddEndpointFilter(SerializeImageWriteAsync)
.DisableAntiforgery()
.Accepts<CropRequest>("application/json")
.RequireRateLimiting("media")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status400BadRequest)
.Produces(StatusCodes.Status404NotFound);

// --- OknoFix (/oknofix) endpoint ---
// RU: Вырезает окно из исходника и помещает под PNG-шаблон вертикальной карточки.
// EN: Crops a window from the original image and places it under the fixed PNG card template.
app.MapPost("/oknofix", async Task<IResult> (WindowCropRequest req, ImagePipelineService imagePipeline, CancellationToken ct) =>
{
    await PruneExpiredAsync(ct);

    if (string.IsNullOrWhiteSpace(req.StoredName))
    {
        return Results.BadRequest(new { error = "storedName is required" });
    }

    var storedName = Path.GetFileName(req.StoredName);
    if (!string.Equals(storedName, req.StoredName, StringComparison.Ordinal))
    {
        return Results.BadRequest(new { error = "invalid storedName" });
    }

    // OknoFix всегда должен работать с исходным файлом (upload-original/*),
    // чтобы кроп оригинала не влиял на шаблонные карточки.
    var originalPathOrig = Path.Combine(uploadOriginalDir, storedName);
    var originalPathFallback = Path.Combine(uploadDir, storedName);
    var originalPath = File.Exists(originalPathOrig) ? originalPathOrig : originalPathFallback;
    if (!File.Exists(originalPath))
    {
        return Results.NotFound(new { error = "original file not found" });
    }

    try
    {
        // 1) Кадр: режем исходник по прямоугольнику из UI (в координатах оригинала).
        using var src = await Image.LoadAsync<SixLabors.ImageSharp.PixelFormats.Rgba32>(originalPath, ct);

        var imgW = src.Width;
        var imgH = src.Height;
        if (imgW <= 0 || imgH <= 0)
        {
            return Results.BadRequest(new { error = "invalid image" });
        }

        var x = (int)Math.Round(req.X);
        var y = (int)Math.Round(req.Y);
        var w = (int)Math.Round(req.W);
        var h = (int)Math.Round(req.H);

        if (w <= 0 || h <= 0)
        {
            return Results.BadRequest(new { error = "invalid crop rect" });
        }

        if (x < 0) x = 0;
        if (y < 0) y = 0;
        if (x >= imgW) x = imgW - 1;
        if (y >= imgH) y = imgH - 1;

        if (w > imgW - x) w = imgW - x;
        if (h > imgH - y) h = imgH - y;

        if (w <= 0 || h <= 0)
        {
            return Results.BadRequest(new { error = "empty crop after clamp" });
        }

        using var cropped = src.Clone(ctx => ctx.Crop(new Rectangle(x, y, w, h)));

        // 2) Готовим полотно под PNG-шаблон.
        using var baseOverlay = File.Exists(oknoFixOverlayPath)
            ? await Image.LoadAsync<SixLabors.ImageSharp.PixelFormats.Rgba32>(oknoFixOverlayPath, ct)
            : null;
        var outW = baseOverlay?.Width ?? 1920;
        var outH = baseOverlay?.Height ?? 1080;

        // Область, в которую должен вписаться кадр внутри шаблона — внутреннее окно PNG.
        // Координаты окна заданы в пикселях для исходного PNG 1920x1080:
        // windowX = 593, windowY = 79, windowW = 735, windowH = 922.
        const double templateW = 1920.0;
        const double templateH = 1080.0;
        const double windowPxX = 593.0;
        const double windowPxY = 79.0;
        const double windowPxW = 735.0;
        const double windowPxH = 922.0;

        // Масштабируем геометрию окна под фактический размер PNG (outW/outH).
        var scaleX = outW / templateW;
        var scaleY = outH / templateH;
        var k = (scaleX + scaleY) / 2.0;

        var winX = windowPxX * k;
        var winY = windowPxY * k;
        var winW = windowPxW * k;
        var winH = windowPxH * k;

        // Размер выделения не должен определять размер промежуточного буфера.
        var targetW = (int)Math.Round(winW);
        var targetH = (int)Math.Round(winH);
        cropped.Mutate(p => p.Resize(new ResizeOptions
        {
            Mode = ResizeMode.Crop,
            Size = new Size(targetW, targetH)
        }));

        var bgColor = new SixLabors.ImageSharp.PixelFormats.Rgba32(243, 244, 246, 255);
        using var output = new Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(outW, outH, bgColor);

        // Выравниваем отмасштабированный кадр по окну внутри PNG.
        var dstX = (int)Math.Round(winX + (winW - targetW) / 2.0);
        var dstY = (int)Math.Round(winY + (winH - targetH) / 2.0);

        // Сначала рисуем кропнутую картинку, затем поверх неё — PNG-шаблон
        output.Mutate(p => p.DrawImage(cropped, new Point(dstX, dstY), 1f));

        if (baseOverlay != null)
        {
            output.Mutate(p => p.DrawImage(baseOverlay, new Point(0, 0), 1f));
        }

        return await SaveCompositeAsync(output, "oknofix", [storedName], imagePipeline, ct);
    }
    catch (Exception ex) when (ex is UnknownImageFormatException or InvalidImageContentException)
    {
        return Results.BadRequest(new { error = "invalid image" });
    }
})
.DisableAntiforgery()
.Accepts<WindowCropRequest>("application/json")
.RequireRateLimiting("media")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status400BadRequest)
.Produces(StatusCodes.Status404NotFound);

// --- OknoScale endpoint ---
// RU: Делает вариативную вертикальную карточку с изменяемой шириной окна и скруглёнными углами.
// EN: Builds an experimental vertical card with adjustable window width and rounded corners.
app.MapPost("/oknoscale", async Task<IResult> (WindowCropRequest req, ImagePipelineService imagePipeline, CancellationToken ct) =>
{
    await PruneExpiredAsync(ct);

    if (string.IsNullOrWhiteSpace(req.StoredName))
    {
        return Results.BadRequest(new { error = "storedName is required" });
    }

    var storedName = Path.GetFileName(req.StoredName);
    if (!string.Equals(storedName, req.StoredName, StringComparison.Ordinal))
    {
        return Results.BadRequest(new { error = "invalid storedName" });
    }

    // OknoScale также должен всегда опираться на исходник (upload-original/*).
    var originalPathOrig = Path.Combine(uploadOriginalDir, storedName);
    var originalPathFallback = Path.Combine(uploadDir, storedName);
    var originalPath = File.Exists(originalPathOrig) ? originalPathOrig : originalPathFallback;
    if (!File.Exists(originalPath))
    {
        return Results.NotFound(new { error = "original file not found" });
    }

    try
    {
        using var src = await Image.LoadAsync<SixLabors.ImageSharp.PixelFormats.Rgba32>(originalPath, ct);

        var imgW = src.Width;
        var imgH = src.Height;
        if (imgW <= 0 || imgH <= 0)
        {
            return Results.BadRequest(new { error = "invalid image" });
        }

        var x = (int)Math.Round(req.X);
        var y = (int)Math.Round(req.Y);
        var w = (int)Math.Round(req.W);
        var h = (int)Math.Round(req.H);

        if (w <= 0 || h <= 0)
        {
            return Results.BadRequest(new { error = "invalid crop rect" });
        }

        if (x < 0) x = 0;
        if (y < 0) y = 0;
        if (x >= imgW) x = imgW - 1;
        if (y >= imgH) y = imgH - 1;

        if (w > imgW - x) w = imgW - x;
        if (h > imgH - y) h = imgH - y;

        if (w <= 0 || h <= 0)
        {
            return Results.BadRequest(new { error = "empty crop after clamp" });
        }

        using var cropped = src.Clone(ctx => ctx.Crop(new Rectangle(x, y, w, h)));

        const int outW = 1920;
        const int outH = 1080;

        // Масштабируем кроп в центральное окно с однотонным фоном.
        var bgColor = new SixLabors.ImageSharp.PixelFormats.Rgba32(243, 244, 246, 255);
        using var output = new Image<SixLabors.ImageSharp.PixelFormats.Rgba32>(outW, outH, bgColor);

        // Как в OknoScale: фиксированная высота 80%, боковые ручки ограничены 95% ширины.
        var maxContentW = outW * 0.95;
        var maxContentH = outH * 0.8;
        var scaleToW = maxContentW / w;
        var scaleToH = maxContentH / h;
        var scale = Math.Min(scaleToW, scaleToH);
        if (scale <= 0) scale = 1;

        var targetW = (int)Math.Round(w * scale);
        var targetH = (int)Math.Round(h * scale);
        if (targetW < 1) targetW = 1;
        if (targetH < 1) targetH = 1;

        cropped.Mutate(p => p.Resize(targetW, targetH));

        var dstX = (outW - targetW) / 2;
        var dstY = (outH - targetH) / 2;

        // Рисуем кроп по центру
        output.Mutate(p => p.DrawImage(cropped, new Point(dstX, dstY), 1f));

        // Скругляем только углы центрального окна (там, где лежит картинка), а не всю карточку.
        const int baseCornerRadius = 8; // ещё в ~2 раза меньше
        var r = Math.Min(baseCornerRadius, Math.Min(targetW, targetH) / 2);
        var r2 = r * r;

        var left = dstX;
        var right = dstX + targetW - 1;
        var top = dstY;
        var bottom = dstY + targetH - 1;
        var cxLeft = left + r;
        var cxRight = right - r;
        var cyTop = top + r;
        var cyBottom = bottom - r;

        output.ProcessPixelRows(accessor =>
        {
            for (var yy = top; yy <= bottom; yy++)
            {
                var row = accessor.GetRowSpan(yy);
                for (var xx = left; xx <= right; xx++)
                {
                    bool outside = false;

                    if (xx < cxLeft && yy < cyTop)
                    {
                        var dx = cxLeft - xx;
                        var dy = cyTop - yy;
                        outside = dx * dx + dy * dy > r2;
                    }
                    else if (xx > cxRight && yy < cyTop)
                    {
                        var dx = xx - cxRight;
                        var dy = cyTop - yy;
                        outside = dx * dx + dy * dy > r2;
                    }
                    else if (xx < cxLeft && yy > cyBottom)
                    {
                        var dx = cxLeft - xx;
                        var dy = yy - cyBottom;
                        outside = dx * dx + dy * dy > r2;
                    }
                    else if (xx > cxRight && yy > cyBottom)
                    {
                        var dx = xx - cxRight;
                        var dy = yy - cyBottom;
                        outside = dx * dx + dy * dy > r2;
                    }

                    if (outside)
                    {
                        // Затираем угол обратно цветом фона, чтобы углы картинки стали визуально скруглёнными.
                        row[xx] = bgColor;
                    }
                }
            }
        });

        return await SaveCompositeAsync(output, "oknoscale", [storedName], imagePipeline, ct);
    }
    catch (Exception ex) when (ex is UnknownImageFormatException or InvalidImageContentException)
    {
        return Results.BadRequest(new { error = "invalid image" });
    }
})
.DisableAntiforgery()
.Accepts<WindowCropRequest>("application/json")
.RequireRateLimiting("media")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status400BadRequest)
.Produces(StatusCodes.Status404NotFound);

// --- Video processing endpoint ---
var videoLibrary = new VideoLibrary(videoHistoryStore, videoDir, videoOutDir, app.Logger);
await videoLibrary.RecoverInterruptedDeletesAsync();

async Task<IResult> PrepareVideoAsync(VideoProcessRequest req, HttpContext http, IFfmpegJobQueue queue, bool planOnly)
{
    if ((req.RotateDeg ?? 0) % 90 != 0 || req.Speed is < 0.25 or > 2 ||
        req.OutputAspectRatio is < 0.1 or > 10 || req.OutputWidth is < 0 or > 1280 ||
        req.TargetSizeMb is < 0.1 or > 2048 || req.Segments?.Any(s => s is null) == true)
    {
        return Results.BadRequest(new { error = "invalid video settings" });
    }

    var clipByStoredName = new Dictionary<string, VideoProcessClip>(StringComparer.Ordinal);
    if (req.SourceClips is not null)
    {
        foreach (var rawClip in req.SourceClips)
        {
            if (rawClip is null || rawClip.OffsetX is < 0 or > 1 || rawClip.OffsetY is < 0 or > 1 ||
                rawClip.Zoom is < 1 or > 8 || (rawClip.RotateDeg ?? 0) % 90 != 0 ||
                rawClip.Speed is < 0.25 or > 2 || rawClip.AudioTrack is < -1 ||
                rawClip.Segments?.Any(s => s is null) == true)
            {
                return Results.BadRequest(new { error = "invalid sourceClips" });
            }

            var clipStoredName = Path.GetFileName(rawClip.StoredName ?? string.Empty);
            if (string.IsNullOrWhiteSpace(clipStoredName) || !string.Equals(clipStoredName, rawClip.StoredName, StringComparison.Ordinal))
            {
                return Results.BadRequest(new { error = "invalid sourceClips" });
            }

            if (clipByStoredName.ContainsKey(clipStoredName))
            {
                continue;
            }

            clipByStoredName[clipStoredName] = rawClip with { StoredName = clipStoredName };
        }
    }

    var sourceStoredNames = new List<string>();
    var sourceSeen = new HashSet<string>(StringComparer.Ordinal);
    if (req.SourceStoredNames is not null)
    {
        foreach (var raw in req.SourceStoredNames)
        {
            var candidate = Path.GetFileName(raw ?? string.Empty);
            if (string.IsNullOrWhiteSpace(candidate) || !string.Equals(candidate, raw, StringComparison.Ordinal))
            {
                return Results.BadRequest(new { error = "invalid sourceStoredNames" });
            }

            if (sourceSeen.Add(candidate))
            {
                sourceStoredNames.Add(candidate);
            }
        }
    }

    if (sourceStoredNames.Count == 0 && clipByStoredName.Count > 0)
    {
        sourceStoredNames.AddRange(clipByStoredName.Keys);
    }

    if (sourceStoredNames.Count == 0)
    {
        var storedName = Path.GetFileName(req.StoredName ?? string.Empty);
        if (string.IsNullOrWhiteSpace(storedName) || !string.Equals(storedName, req.StoredName, StringComparison.Ordinal))
        {
            return Results.BadRequest(new { error = "invalid storedName" });
        }

        sourceStoredNames.Add(storedName);
    }

    var normalizedSourceClips = sourceStoredNames
        .Select(name =>
        {
            if (clipByStoredName.TryGetValue(name, out var clip))
            {
                return clip;
            }
            return new VideoProcessClip(name, null, null, null);
        })
        .ToArray();

    var inputPaths = new List<string>(sourceStoredNames.Count);
    foreach (var sourceStoredName in sourceStoredNames)
    {
        var inputPath = Path.Combine(videoDir, sourceStoredName);
        if (!File.Exists(inputPath))
        {
            return Results.NotFound(new { error = "video not found", storedName = sourceStoredName });
        }

        inputPaths.Add(inputPath);
    }

    var createdAt = DateTimeOffset.UtcNow;
    var outName = $"{createdAt:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.mp4";
    var outPath = Path.Combine(videoOutDir, outName);

    string? overlayRelativePath = null;
    if (!string.IsNullOrWhiteSpace(req.OverlayTemplateRelativePath))
    {
        var expectedPrefix = "video-overlays/";
        var normalized = req.OverlayTemplateRelativePath.Replace('\\', '/');
        if (!normalized.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return Results.BadRequest(new { error = "invalid overlay path" });
        }

        var fileName = Path.GetFileName(normalized);
        if (string.IsNullOrWhiteSpace(fileName) || !string.Equals(normalized, $"{expectedPrefix}{fileName}", StringComparison.OrdinalIgnoreCase))
        {
            return Results.BadRequest(new { error = "invalid overlay path" });
        }

        var overlayAbsolutePath = Path.Combine(videoOverlayDir, fileName);
        if (!File.Exists(overlayAbsolutePath))
        {
            return Results.BadRequest(new { error = "overlay not found" });
        }

        overlayRelativePath = $"{expectedPrefix}{fileName}";
    }

    var correlationId = http.TraceIdentifier;
    var reqForJob = req with
    {
        StoredName = sourceStoredNames[0],
        SourceStoredNames = sourceStoredNames.ToArray(),
        SourceClips = normalizedSourceClips,
        OverlayTemplateRelativePath = overlayRelativePath
    };
    var history = await videoHistoryStore.ReadAsync(http.RequestAborted);
    if (history.Any(item => item.AudioTrackCount is null && sourceStoredNames.Contains(item.StoredName)))
        history = await videoLibrary.ReadAsync(http.RequestAborted);
    var sources = new List<(double DurationSeconds, int AudioTrackCount)>(sourceStoredNames.Count);
    foreach (var name in sourceStoredNames)
    {
        var source = history.FirstOrDefault(x => x.Kind != "processed" && x.StoredName == name);
        if (source is null) return Results.NotFound(new { code = "video_not_found", error = "video not found" });
        sources.Add((source.DurationSeconds, source.AudioTrackCount ?? -1));
    }

    var plan = queue.Plan(reqForJob, sources);
    if (planOnly) return Results.Ok(plan);
    if (!plan.CanExport) return Results.UnprocessableEntity(new { code = plan.Error, plan });

    EnqueueResult enqueue;
    lock (MediaTools.VideoFileGate)
    {
        if (inputPaths.Any(path => !File.Exists(path)) ||
            (overlayRelativePath is not null && !File.Exists(Path.Combine(videoOverlayDir, Path.GetFileName(overlayRelativePath)))))
            return Results.NotFound(new { code = "video_not_found", error = "media unavailable" });
        enqueue = queue.Enqueue(reqForJob, inputPaths, outPath, correlationId);
    }
    if (!enqueue.Accepted && enqueue.QueueFull)
    {
        return Results.Json(new { error = "Queue is full" }, statusCode: StatusCodes.Status429TooManyRequests);
    }

    return Results.Accepted($"{http.Request.PathBase}/video/jobs/{enqueue.Job!.JobId}", new
    {
        jobId = enqueue.Job!.JobId,
        status = enqueue.Job.Status,
        createdAt = enqueue.Job.CreatedAtUtc,
        ttlAt = enqueue.Job.TtlAtUtc,
        plan
    });
}

app.MapPost("/video-plan", (VideoProcessRequest req, HttpContext http, IFfmpegJobQueue queue) =>
    PrepareVideoAsync(req, http, queue, planOnly: true))
.DisableAntiforgery()
.RequireRateLimiting("media-interactive")
.Produces<VideoExportPlan>()
.Produces(StatusCodes.Status400BadRequest)
.Produces(StatusCodes.Status404NotFound);

app.MapPost("/video-process", (VideoProcessRequest req, HttpContext http, IFfmpegJobQueue queue) =>
    PrepareVideoAsync(req, http, queue, planOnly: false))
.DisableAntiforgery()
.RequireRateLimiting("media")
.Accepts<VideoProcessRequest>("application/json")
.Produces(StatusCodes.Status202Accepted)
.Produces(StatusCodes.Status400BadRequest)
.Produces(StatusCodes.Status404NotFound)
.Produces(StatusCodes.Status422UnprocessableEntity)
.Produces(StatusCodes.Status429TooManyRequests);

app.MapGet("/video/jobs/{jobId:guid}", (Guid jobId, IFfmpegJobQueue queue) =>
{
    var job = queue.Get(jobId);
    if (job is null)
    {
        return Results.NotFound(new { error = "job not found" });
    }

    return Results.Ok(new
    {
        job.JobId,
        job.CreatedAtUtc,
        job.TtlAtUtc,
        job.RequestedMode,
        job.ResolvedMode,
        job.RamDecision,
        job.Plan,
        job.DurationSeconds,
        job.Status,
        job.Progress,
        job.Error,
        job.RelativeOutputPath
    });
})
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status404NotFound);

app.MapGet("/video/upload-jobs/{jobId:guid}", (Guid jobId, IUploadNormalizeQueue normalizeQueue) =>
{
    var job = normalizeQueue.Get(jobId);
    if (job is null)
    {
        return Results.NotFound(new { error = "job not found" });
    }

    if (job.TtlAtUtc <= DateTimeOffset.UtcNow)
    {
        return Results.NotFound(new { error = "job expired" });
    }

    return Results.Ok(new
    {
        job.JobId,
        job.CreatedAtUtc,
        job.UpdatedAtUtc,
        job.Status,
        progress = $"{Math.Clamp(job.ProgressPercent, 0, 100)}%",
        job.Error,
        job.StoredName,
        job.RelativePath,
        job.Size,
        job.DurationSeconds
    });
})
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status404NotFound);

app.MapPost("/video/upload-jobs/{jobId:guid}/cancel", (Guid jobId, IUploadNormalizeQueue normalizeQueue) =>
    normalizeQueue.Cancel(jobId)
        ? Results.Ok(new { ok = true, jobId })
        : Results.NotFound(new { error = "job not found or cannot be canceled" }))
.DisableAntiforgery()
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status404NotFound);

app.MapPost("/video/jobs/{jobId:guid}/cancel", (Guid jobId, IFfmpegJobQueue queue) =>
{
    var canceled = queue.Cancel(jobId);
    if (!canceled)
    {
        return Results.NotFound(new { error = "job not found or cannot be canceled" });
    }

    return Results.Ok(new { ok = true, jobId });
})
.DisableAntiforgery()
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status404NotFound);

// --- Video history endpoints ---
app.MapGet("/video-history", async Task<IResult> (CancellationToken ct) =>
{
    await PruneExpiredAsync(ct);
    var items = await videoLibrary.ReadAsync(ct);
    return Results.Ok(items.OrderByDescending(x => x.CreatedAt));
})
.Produces(StatusCodes.Status200OK);

// Chromium cannot select a second MP4 audio track via HTMLMediaElement.audioTracks.
app.MapGet("/video/audio/{storedName}/{track:int}", async Task<IResult> (string storedName, int track, HttpContext http, CancellationToken ct) =>
{
    var history = await videoHistoryStore.ReadAsync(ct);
    var item = history.FirstOrDefault(x => x.Kind == "upload" && x.StoredName == storedName);
    if (item is null || track < 1 || track >= (item.AudioTrackCount ?? 0)) return Results.NotFound();
    var path = VideoLibrary.ResolvePath(item, videoDir, videoOutDir);
    if (path is null || !File.Exists(path)) return Results.NotFound();
    http.Response.Headers.CacheControl = "private, no-store";
    return Results.Stream(output => MediaTools.CopyAudioTrackAsync(path, track, output, ct), "audio/mp4");
})
.RequireRateLimiting("audio-preview");

app.MapPost("/delete-video", async Task<IResult> (VideoDeleteRequest req, IFfmpegJobQueue queue, IUploadNormalizeQueue uploads, CancellationToken ct) =>
{
    await PruneExpiredAsync(ct);
    return await videoLibrary.DeleteAsync(req.StoredName, path => queue.IsPathInUse(path) || uploads.IsPathInUse(path), ct);
})
.DisableAntiforgery()
.Accepts<VideoDeleteRequest>("application/json")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status400BadRequest)
.Produces(StatusCodes.Status409Conflict)
.Produces(StatusCodes.Status503ServiceUnavailable)
.Produces(StatusCodes.Status404NotFound);

app.Run();

static async Task<ImageInfo> TryGetImageInfoAsync(string absolutePath, CancellationToken ct)
{
    try
    {
        await using var input = File.OpenRead(absolutePath);
        var info = await Image.IdentifyAsync(input, ct);
        return new ImageInfo(info.Width, info.Height);
    }
    catch
    {
        return new ImageInfo(0, 0);
    }
}

static async Task CreateResizedImageAsync(
    string originalAbsolutePath,
    string outAbsolutePath,
    int targetWidthPx,
    ImagePipelineService imagePipeline,
    CancellationToken ct)
{
    await using var input = File.OpenRead(originalAbsolutePath);
    using var image = await Image.LoadAsync(input, ct);

    var imageWidth = image.Width;
    var imageHeight = image.Height;

    if (imageWidth <= 0 || imageHeight <= 0)
    {
        throw new InvalidOperationException("Invalid image");
    }

    var newHeight = (int)Math.Round(imageHeight * (targetWidthPx / (double)imageWidth));
    newHeight = Math.Max(1, newHeight);

    image.Mutate(x => x.Resize(targetWidthPx, newHeight));

    await imagePipeline.SaveCanonicalJpegAtomicAsync(image, outAbsolutePath, originalAbsolutePath, ct);
}

static void CopyImageAtomic(string source, string destination, bool overwrite)
{
    var temp = $"{destination}.{Guid.NewGuid():N}.tmp";
    try
    {
        File.Copy(source, temp);
        File.Move(temp, destination, overwrite);
    }
    finally
    {
        TryDeleteFile(temp);
    }
}

static async Task CreatePreviewImageAsync(
    string originalAbsolutePath,
    string outAbsolutePath,
    int targetWidthPx,
    ImagePipelineService imagePipeline,
    CancellationToken ct)
{
    await using var input = File.OpenRead(originalAbsolutePath);
    using var image = await Image.LoadAsync(input, ct);

    if (image.Width <= 0 || image.Height <= 0)
    {
        return;
    }

    // Не апскейлим: если картинка уже меньше — просто копируем.
    if (targetWidthPx <= 0 || image.Width <= targetWidthPx)
    {
        CopyImageAtomic(originalAbsolutePath, outAbsolutePath, overwrite: true);
        return;
    }

    var newHeight = (int)Math.Round(image.Height * (targetWidthPx / (double)image.Width));
    newHeight = Math.Max(1, newHeight);

    image.Mutate(x => x.Resize(targetWidthPx, newHeight));

    await imagePipeline.SaveCanonicalJpegAtomicAsync(image, outAbsolutePath, originalAbsolutePath, ct);
}

static string SanitizeExtension(string? ext)
{
    if (string.IsNullOrWhiteSpace(ext))
    {
        return string.Empty;
    }

    // Оставляем только '.', буквы/цифры; иначе убираем расширение.
    var sb = new StringBuilder(ext.Length);
    foreach (var ch in ext)
    {
        if (ch == '.' || char.IsLetterOrDigit(ch))
        {
            sb.Append(ch);
        }
    }

    var cleaned = sb.ToString();
    if (cleaned.Length > 16) // защита от очень длинных “расширений”
    {
        return string.Empty;
    }

    return cleaned;
}

async Task<IResult> SaveCompositeAsync(
    Image image, string kind, string[] sources, ImagePipelineService pipeline,
    CancellationToken ct, ImageEditParams? editParams = null)
{
    var fileName = MakeCompositeFileName();
    var createdAt = DateTimeOffset.UtcNow;
    var relativePath = $"{(kind == "edit" ? "edits" : kind)}/{fileName}";
    var previewRelativePath = kind == "edit" ? $"edits-preview/{fileName}" : null;
    var entry = new CompositeHistoryItem(kind, createdAt, relativePath, sources, previewRelativePath, editParams);
    var path = GetCompositeAbsolutePath(entry)!;
    try
    {
        await pipeline.SaveCanonicalJpegAtomicAsync(image, path, kind, ct);
        if (previewRelativePath is not null)
        {
            await CreatePreviewImageAsync(path, Path.Combine(editsPreviewDir, fileName), PreviewWidthPx, pipeline, ct);
        }
        await compositesStore.UpdateAsync(items =>
        {
            items.Add(entry);
            return items;
        }, ct);
    }
    catch
    {
        DeleteCompositeFiles(entry);
        throw;
    }

    if (previewRelativePath is not null)
    {
        return Results.Ok(new { ok = true, kind, createdAt, relativePath, previewRelativePath });
    }
    return Results.Ok(new { ok = true, kind, createdAt, relativePath });
}

static ImageEditParams EnsureEditParams(ImageEditParams req)
{
    var color = req.Color ?? new ImageEditColorParams(0, 0, 0, 0, 0);
    var light = req.Light ?? new ImageEditLightParams(0, 0, 0, 0, 0, 0, 0);
    var details = req.Details ?? new ImageEditDetailsParams(0, 0, 0, 0, 0);
    var scene = req.Scene ?? new ImageEditSceneParams(0, 0, 0, 0);
    return req with
    {
        Preset = string.IsNullOrWhiteSpace(req.Preset) ? "None" : req.Preset,
        Color = color,
        Light = light,
        Details = details,
        Scene = scene
    };
}

async Task<(string AbsolutePath, string[] Sources)?> ResolveImageEditSourceAsync(string id, CancellationToken ct)
{
    var storedName = Path.GetFileName(id);
    if (string.IsNullOrWhiteSpace(storedName))
    {
        return null;
    }

    var uploadPath = Path.Combine(uploadDir, storedName);
    if (File.Exists(uploadPath))
    {
        return (uploadPath, new[] { storedName });
    }

    var originalPath = Path.Combine(uploadOriginalDir, storedName);
    if (File.Exists(originalPath))
    {
        return (originalPath, new[] { storedName });
    }

    var composites = await compositesStore.ReadAsync(ct);
    var match = composites.FirstOrDefault(x => string.Equals(Path.GetFileName(x.RelativePath), storedName, StringComparison.OrdinalIgnoreCase));
    if (match is null)
    {
        return null;
    }

    var abs = GetCompositeAbsolutePath(match);
    if (string.IsNullOrWhiteSpace(abs) || !File.Exists(abs))
    {
        return null;
    }

    return (abs, match.Sources ?? Array.Empty<string>());
}

static void TryDeleteFile(string path)
{
    try
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
    catch
    {
        // ignore
    }
}

static async Task<bool> RemoveHistoryEntryAsync(
    AtomicJsonFileStore<List<UploadHistoryItem>> store,
    string storedName,
    CancellationToken ct)
{
    var removed = false;
    await store.UpdateAsync(items =>
    {
        var updated = items.Where(x => !string.Equals(x.StoredName, storedName, StringComparison.Ordinal)).ToList();
        removed = updated.Count != items.Count;
        return updated;
    }, ct);
    return removed;
}

static async Task UpsertResizedInHistoryAsync(
    AtomicJsonFileStore<List<UploadHistoryItem>> store,
    string storedName,
    int width,
    string relativePath,
    CancellationToken ct)
{
    await store.UpdateAsync(items =>
    {
        for (var i = items.Count - 1; i >= 0; i--)
        {
            if (!string.Equals(items[i].StoredName, storedName, StringComparison.Ordinal))
            {
                continue;
            }

            var resized = new Dictionary<int, string>(items[i].Resized ?? new Dictionary<int, string>());
            resized[width] = relativePath;
            items[i] = items[i] with { Resized = resized };
            break;
        }
        return items;
    }, ct);
}

static async Task UpdateHistoryAfterCropAsync(
    AtomicJsonFileStore<List<UploadHistoryItem>> store,
    string storedName,
    int newWidth,
    int newHeight,
    long newSize,
    CancellationToken ct)
{
    await store.UpdateAsync(items =>
    {
        for (var i = items.Count - 1; i >= 0; i--)
        {
            if (!string.Equals(items[i].StoredName, storedName, StringComparison.Ordinal))
            {
                continue;
            }

            items[i] = items[i] with
            {
                Size = newSize,
                ImageWidth = newWidth,
                ImageHeight = newHeight,
                PreviewRelativePath = $"preview/{storedName}",
                Resized = new Dictionary<int, string>(),
                IsCropped = true
            };
            break;
        }
        return items;
    }, ct);
}

record ImageInfo(int Width, int Height);
record ResizeRequest(string StoredName, int Width);
record DeleteRequest(string StoredName);
record CropRequest(string StoredName, int X, int Y, int Width, int Height, int RotateDeg = 0);
record SplitViewRect(double X, double Y, double W, double H, double ViewW, double ViewH)
{
    public Rectangle? MapToPanel(int width, int height)
    {
        if (ViewW < 1 || ViewH < 1 || W <= 0 || H <= 0) return null;
        var scale = (width / ViewW + height / ViewH) / 2;
        var x = Math.Round(X * scale);
        var y = Math.Round(Y * scale);
        var w = Math.Max(1, Math.Round(W * scale));
        var h = Math.Max(1, Math.Round(H * scale));
        var limits = ImageValidationLimits.Default;
        if (!(w <= limits.MaxWidth && h <= limits.MaxHeight && w * h <= limits.MaxPixels
            && x < width && y < height && x + w > 0 && y + h > 0)) return null;
        return new Rectangle((int)x, (int)y, (int)w, (int)h);
    }
}
record SplitRequest(
    string StoredNameA,
    string StoredNameB,
    SplitViewRect A,
    SplitViewRect B
);
record Split3Request(
    string StoredNameA,
    string StoredNameB,
    string StoredNameC,
    SplitViewRect A,
    SplitViewRect B,
    SplitViewRect C
);
record WindowCropRequest(
    string StoredName,
    double X,
    double Y,
    double W,
    double H
);
record CompositeHistoryItem(
    string Kind,
    DateTimeOffset CreatedAt,
    string RelativePath,
    string[] Sources,
    string? PreviewRelativePath = null,
    ImageEditParams? EditParams = null
);
record VideoHistoryItem(
    string Kind,
    string StoredName,
    string OriginalName,
    DateTimeOffset CreatedAt,
    long Size,
    string RelativePath,
    double DurationSeconds,
    int? AudioTrackCount = null
);

record UploadHistoryItem(
    string StoredName,
    string OriginalName,
    DateTimeOffset CreatedAt,
    long Size,
    string OriginalRelativePath,
    string? PreviewRelativePath,
    int? ImageWidth,
    int? ImageHeight,
    Dictionary<int, string> Resized,
    bool IsCropped
);

record CompositeDeleteRequest(string RelativePath);
record VideoDeleteRequest(string StoredName);
record OverlayRenameRequest(string DisplayName);

public record VideoProcessRequest(
    string StoredName,
    string[]? SourceStoredNames,
    VideoProcessClip[]? SourceClips,
    double? TrimStartSec,
    double? TrimEndSec,
    double? CutStartSec,
    double? CutEndSec,
    int OutputWidth,
    double TargetSizeMb,
    double VerticalOffsetPx,
    VideoProcessSegment[]? Segments,
    double? CropX,
    double? CropY,
    double? CropW,
    double? CropH,
    int? RotateDeg,
    bool? FlipH,
    bool? FlipV,
    double? Speed,
    bool? MuteAudio,
    string? EncodingMode,
    string? OverlayTemplateRelativePath,
    double? OutputAspectRatio = null
);

public record VideoProcessSegment(
    double StartSec,
    double EndSec
);

public record VideoProcessClip(
    string StoredName,
    double? TrimStartSec,
    double? TrimEndSec,
    VideoProcessSegment[]? Segments,
    double? OffsetX = null,
    double? OffsetY = null,
    double? Zoom = null,
    int? RotateDeg = null,
    bool? FlipH = null,
    bool? FlipV = null,
    double? Speed = null,
    int? AudioTrack = null
);


public static class HealthEndpoints
{
    public static string GetAppVersion() =>
        typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.6.0";

    public static IResult CreateReadyResult(IReadOnlyList<string> failures)
    {
        var version = GetAppVersion();
        if (failures.Count > 0)
        {
            return Results.Json(new { status = "not-ready", failures }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
        return Results.Ok(new { status = "ready", version });
    }
}

public partial class Program { }
