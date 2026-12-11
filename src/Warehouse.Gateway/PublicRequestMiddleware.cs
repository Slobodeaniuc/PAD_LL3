namespace Warehouse.Gateway;

/// <summary>The public boundary must not accept routing instructions reserved for peer API calls.</summary>
public sealed class PublicRequestMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context)
    {
        foreach (string header in context.Request.Headers.Keys
                     .Where(h => h.StartsWith("X-Internal-", StringComparison.OrdinalIgnoreCase)).ToArray())
            context.Request.Headers.Remove(header);
        return next(context);
    }
}
