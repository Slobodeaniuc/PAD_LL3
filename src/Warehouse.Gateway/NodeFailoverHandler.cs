using System.Collections.Concurrent;
using System.Net;
using Consul;
using Polly;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace Warehouse.Gateway;

public sealed class NodeResilienceOptions
{
    public int TimeoutMilliseconds { get; set; } = 2500;
    public int BreakMilliseconds { get; set; } = 10000;
}

public interface IHealthyNodeResolver
{
    Task<IReadOnlyList<Uri>> ResolveAsync(CancellationToken ct);
}

public sealed class ConsulNodeResolver(IConsulClient consul) : IHealthyNodeResolver
{
    public async Task<IReadOnlyList<Uri>> ResolveAsync(CancellationToken ct)
    {
        var entries = await consul.Health.Service("warehouse-node", "", true, ct);
        return entries.Response.Select(e => new UriBuilder("http", e.Service.Address, e.Service.Port).Uri).ToArray();
    }
}

/// <summary>Shared across Ocelot handler instances; each downstream authority has its own circuit.</summary>
public sealed class NodeCircuitRegistry(NodeResilienceOptions options, ILogger<NodeCircuitRegistry> logger)
{
    private readonly ConcurrentDictionary<string, Lazy<ResiliencePipeline<HttpResponseMessage>>> _pipelines = new();

    public ResiliencePipeline<HttpResponseMessage> For(Uri node) =>
        _pipelines.GetOrAdd(node.GetLeftPart(UriPartial.Authority), authority => new(() =>
            new ResiliencePipelineBuilder<HttpResponseMessage>()
                .AddCircuitBreaker(new CircuitBreakerStrategyOptions<HttpResponseMessage>
                {
                    FailureRatio = 0.5,
                    SamplingDuration = TimeSpan.FromSeconds(30),
                    MinimumThroughput = 2,
                    BreakDuration = TimeSpan.FromMilliseconds(options.BreakMilliseconds),
                    ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
                        .Handle<HttpRequestException>()
                        .Handle<TimeoutRejectedException>()
                        .HandleResult(r => (int)r.StatusCode >= 500),
                    OnOpened = args =>
                    {
                        logger.LogWarning("Circuit opened for {Node} for {Duration}.", authority, args.BreakDuration);
                        return ValueTask.CompletedTask;
                    }
                })
                .AddTimeout(TimeSpan.FromMilliseconds(options.TimeoutMilliseconds))
                .Build())).Value;
}

/// <summary>
/// Ocelot selects the initial node by Round-Robin. Read failures are retried on distinct
/// healthy Consul instances. Writes are never replayed after an uncertain downstream outcome.
/// </summary>
public sealed class NodeFailoverHandler(
    NodeCircuitRegistry circuits,
    IHealthyNodeResolver resolver,
    ILogger<NodeFailoverHandler> logger) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var original = request.RequestUri ?? throw new InvalidOperationException("Missing downstream URI.");
        var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Uri target = original;
        bool canReplay = request.Method == HttpMethod.Get || request.Method == HttpMethod.Head;
        byte[]? body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(ct);

        for (int attempt = 0; attempt < (canReplay ? 3 : 1); attempt++)
        {
            attempted.Add(target.GetLeftPart(UriPartial.Authority));
            HttpResponseMessage? response = null;
            try
            {
                using var outgoing = Clone(request, target, body);
                response = await circuits.For(target).ExecuteAsync(
                    async token => await base.SendAsync(outgoing, token), ct);
                if ((int)response.StatusCode < 500 || !canReplay)
                    return WithDiagnostics(response, original, attempt);
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutRejectedException or BrokenCircuitException)
            {
                logger.LogWarning(ex, "Downstream attempt failed for {Node}.", target.Authority);
            }

            if (!canReplay || attempt == 2)
                return WithDiagnostics(response ?? Unavailable(), original, attempt);

            IReadOnlyList<Uri> nodes;
            try { nodes = await resolver.ResolveAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Consul could not resolve a failover node.");
                return WithDiagnostics(response ?? Unavailable(), original, attempt);
            }
            Uri? alternative = nodes.FirstOrDefault(n => !attempted.Contains(n.GetLeftPart(UriPartial.Authority)));
            if (alternative is null)
                return WithDiagnostics(response ?? Unavailable(), original, attempt);

            response?.Dispose();
            target = new UriBuilder(original) { Host = alternative.Host, Port = alternative.Port }.Uri;
        }
        throw new InvalidOperationException("Unreachable failover state.");
    }

    private static HttpResponseMessage WithDiagnostics(HttpResponseMessage response, Uri original, int attempt)
    {
        if (attempt > 0)
        {
            response.Headers.TryAddWithoutValidation("X-Failover-From", original.Authority);
            response.Headers.TryAddWithoutValidation("X-Failover-Attempts", (attempt + 1).ToString());
        }
        return response;
    }

    private static HttpResponseMessage Unavailable() => new(HttpStatusCode.ServiceUnavailable)
    {
        Content = new StringContent("{\"error\":\"No responsive warehouse node is available.\"}",
            System.Text.Encoding.UTF8, "application/json")
    };

    private static HttpRequestMessage Clone(HttpRequestMessage source, Uri target, byte[]? body)
    {
        var clone = new HttpRequestMessage(source.Method, target)
        {
            Version = source.Version,
            VersionPolicy = source.VersionPolicy
        };
        foreach (var header in source.Headers)
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        // Let the transport derive Host from the actual destination selected for this attempt.
        clone.Headers.Host = null;
        foreach (var option in source.Options)
            clone.Options.Set(new HttpRequestOptionsKey<object?>(option.Key), option.Value);
        if (body is not null)
        {
            clone.Content = new ByteArrayContent(body);
            foreach (var header in source.Content!.Headers)
                clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        return clone;
    }
}
