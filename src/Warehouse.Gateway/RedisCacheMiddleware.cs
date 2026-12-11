using System.Text.Json;
using System.Text;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using StackExchange.Redis;

namespace Warehouse.Gateway;

public class CacheOptions
{
    public int TtlSeconds { get; set; } = 30;
}

public record CachedGatewayResponse(byte[] Body, string ContentType, string? ServedBy, string? OwnerShard);

public interface ICacheStore
{
    Task<long?> GetGenerationAsync(CancellationToken ct);
    Task<(CachedGatewayResponse? Entry, int? TtlSeconds)> GetAsync(string key, CancellationToken ct);
    Task SetAsync(string key, CachedGatewayResponse value, TimeSpan ttl, CancellationToken ct);
    Task InvalidateByPrefixAsync(string prefix, CancellationToken ct);
}

public class RedisCacheStore : ICacheStore
{
    private const string GenerationKey = "cache:v2:generation";
    private readonly IConnectionMultiplexer _redis;

    public RedisCacheStore(IConnectionMultiplexer redis)
    {
        _redis = redis;
    }

    public async Task<long?> GetGenerationAsync(CancellationToken ct)
    {
        try
        {
            var value = await _redis.GetDatabase().StringGetAsync(GenerationKey);
            return value.HasValue ? (long)value : 0;
        }
        catch { return null; }
    }

    public async Task<(CachedGatewayResponse? Entry, int? TtlSeconds)> GetAsync(string key, CancellationToken ct)
    {
        try
        {
            var db = _redis.GetDatabase();
            var valTask = db.StringGetAsync(key);
            var ttlTask = db.KeyTimeToLiveAsync(key);
            await Task.WhenAll(valTask, ttlTask);

            if (!valTask.Result.HasValue)
                return (null, null);

            var entry = JsonSerializer.Deserialize<CachedGatewayResponse>((byte[])valTask.Result!);
            int? ttl = ttlTask.Result.HasValue ? Math.Max(1, (int)ttlTask.Result.Value.TotalSeconds) : null;
            return (entry, ttl);
        }
        catch
        {
            return (null, null);
        }
    }

    public async Task SetAsync(string key, CachedGatewayResponse value, TimeSpan ttl, CancellationToken ct)
    {
        try
        {
            var db = _redis.GetDatabase();
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
            await db.StringSetAsync(key, bytes, ttl);
        }
        catch
        {
            // Degrade gracefully if Redis is transiently unreachable
        }
    }

    public async Task InvalidateByPrefixAsync(string prefix, CancellationToken ct)
    {
        try
        {
            // An in-flight GET may finish after this write. Its old generation stays
            // unreachable, even if it stores its response after invalidation. TTL reclaims it.
            await _redis.GetDatabase().StringIncrementAsync(GenerationKey);
        }
        catch
        {
            // Degrade gracefully if Redis is transiently unreachable
        }
    }
}

public class RedisCacheMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ICacheStore _store;
    private readonly TimeSpan _ttl;

    public RedisCacheMiddleware(RequestDelegate next, ICacheStore store, CacheOptions options)
    {
        _next = next;
        _store = store;
        _ttl = TimeSpan.FromSeconds(Math.Max(1, options.TtlSeconds));
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/api"))
        {
            await _next(context);
            return;
        }

        string method = context.Request.Method;

        if (HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsDelete(method))
        {
            var output = context.Response.Body;
            using var writeBuffer = new MemoryStream();
            context.Response.Body = writeBuffer;
            try
            {
                await _next(context);
                if (context.Response.StatusCode is >= 200 and < 300)
                    await _store.InvalidateByPrefixAsync("cache:/api/", context.RequestAborted);
                writeBuffer.Position = 0;
                await writeBuffer.CopyToAsync(output, context.RequestAborted);
            }
            finally { context.Response.Body = output; }
            return;
        }

        if (!HttpMethods.IsGet(method) || ShouldBypassCache(context.Request))
        {
            await _next(context);
            return;
        }

        // Let MVC negotiate media types. Distinct Accept headers must never share a variant,
        // including quality values, exclusions and the client's preference order.
        string accept = context.Request.Headers.Accept.ToString();
        long? generation = await _store.GetGenerationAsync(context.RequestAborted);
        if (generation is null)
        {
            context.Response.Headers["X-Cache"] = "BYPASS";
            await _next(context);
            return;
        }
        string variant = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(accept)));
        string key = $"cache:{context.Request.Path}{context.Request.QueryString}:v={generation}:accept={variant}";
        context.Response.Headers.Vary = "Accept";

        var (cached, remainingTtl) = await _store.GetAsync(key, context.RequestAborted);
        if (cached is not null)
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = cached.ContentType;
            context.Response.Headers["X-Cache"] = "HIT";
            if (remainingTtl.HasValue)
                context.Response.Headers["X-Cache-TTL"] = remainingTtl.Value.ToString();
            if (!string.IsNullOrWhiteSpace(cached.ServedBy))
                context.Response.Headers["X-Served-By"] = cached.ServedBy;
            if (!string.IsNullOrWhiteSpace(cached.OwnerShard))
                context.Response.Headers["X-Owner-Shard"] = cached.OwnerShard;

            await context.Response.Body.WriteAsync(cached.Body, context.RequestAborted);
            return;
        }

        var originalBody = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;

        try
        {
            await _next(context);

            buffer.Position = 0;
            var bodyBytes = buffer.ToArray();

            if (context.Response.StatusCode == StatusCodes.Status200OK
                && !context.Response.Headers.ContainsKey("X-Degraded-Shards"))
            {
                context.Response.Headers["X-Cache"] = "MISS";
                var entry = new CachedGatewayResponse(
                    bodyBytes,
                    context.Response.ContentType ?? "application/json",
                    context.Response.Headers.TryGetValue("X-Served-By", out var sb) ? sb.ToString() : null,
                    context.Response.Headers.TryGetValue("X-Owner-Shard", out var os) ? os.ToString() : null);

                await _store.SetAsync(key, entry, _ttl, context.RequestAborted);
            }
            else if (context.Response.Headers.ContainsKey("X-Degraded-Shards"))
            {
                context.Response.Headers["X-Cache"] = "BYPASS";
            }

            buffer.Position = 0;
            await buffer.CopyToAsync(originalBody, context.RequestAborted);
        }
        finally
        {
            context.Response.Body = originalBody;
        }
    }

    private static bool ShouldBypassCache(HttpRequest request) =>
        request.Headers.ContainsKey("X-Simulate-Fail-Node")
        || request.Headers.CacheControl.ToString().Contains("no-cache", StringComparison.OrdinalIgnoreCase);
}
