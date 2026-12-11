using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Warehouse.Gateway;
using Xunit;

namespace Warehouse.Tests;

public class ResilienceHandlerTests
{
    [Fact]
    public async Task ReadFailures_OpenOnlyTheBadNodeCircuitAndFailOverToHealthyNode()
    {
        int badCalls = 0;
        var circuits = NewRegistry();
        using var handler = NewHandler(circuits, (req, _) =>
        {
            if (req.RequestUri!.Host == "bad")
            {
                Interlocked.Increment(ref badCalls);
                throw new HttpRequestException("Connection refused");
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("healthy") });
        });
        using var client = new HttpMessageInvoker(handler);
        for (int i = 0; i < 3; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "http://bad:8080/api/sales?region=EU");
            using var response = await client.SendAsync(request, CancellationToken.None);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("healthy", await response.Content.ReadAsStringAsync());
            Assert.Equal("bad:8080", response.Headers.GetValues("X-Failover-From").Single());
        }
        Assert.Equal(2, badCalls); // Third request must skip the open node without touching the transport.
        using var healthy = await client.SendAsync(new(HttpMethod.Get, "http://good:8080/api/sales"), CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, healthy.StatusCode);
    }

    [Fact]
    public async Task TimeoutOnOneNode_RetriesReadWithItsPathQueryAndAcceptPreserved()
    {
        var circuits = NewRegistry(timeoutMs: 100);
        using var handler = NewHandler(circuits, async (req, ct) =>
        {
            if (req.RequestUri!.Host == "bad")
                await Task.Delay(5000, ct);
            Assert.Equal("/api/sales?region=EU", req.RequestUri!.PathAndQuery);
            Assert.Equal("application/xml", req.Headers.Accept.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var client = new HttpMessageInvoker(handler);
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://bad:8080/api/sales?region=EU");
        request.Headers.Accept.ParseAdd("application/xml");
        using var response = await client.SendAsync(request, CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.Contains("X-Failover-From"));
    }

    [Fact]
    public async Task Post_IsNotReplayedAfterAnUncertainTransportFailure()
    {
        int calls = 0;
        using var handler = NewHandler(NewRegistry(), (_, _) =>
        {
            calls++;
            throw new HttpRequestException("Response lost after sending request");
        });
        using var client = new HttpMessageInvoker(handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://bad:8080/api/sales")
            { Content = new StringContent("{}") };
        using var response = await client.SendAsync(request, CancellationToken.None);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task CallerCancellation_IsPropagatedWithoutFailover()
    {
        int calls = 0;
        using var handler = NewHandler(NewRegistry(), async (_, ct) =>
        {
            calls++;
            await Task.Delay(5000, ct);
            return new(HttpStatusCode.OK);
        });
        using var client = new HttpMessageInvoker(handler);
        using var cts = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.SendAsync(new(HttpMethod.Get, "http://bad:8080/api/sales"), cts.Token));
        Assert.Equal(1, calls);
    }

    private static NodeCircuitRegistry NewRegistry(int timeoutMs = 2500) =>
        new(new NodeResilienceOptions { TimeoutMilliseconds = timeoutMs }, NullLogger<NodeCircuitRegistry>.Instance);

    private static NodeFailoverHandler NewHandler(NodeCircuitRegistry registry,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(registry, new Nodes(), NullLogger<NodeFailoverHandler>.Instance) { InnerHandler = new Transport(send) };

    private sealed class Nodes : IHealthyNodeResolver
    {
        public Task<IReadOnlyList<Uri>> ResolveAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Uri>>([new("http://bad:8080"), new("http://good:8080")]);
    }

    private sealed class Transport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }
}
