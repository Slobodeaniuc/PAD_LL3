using Microsoft.AspNetCore.Http;
using Warehouse.Node.Services;
using Xunit;

namespace Warehouse.Tests;

public class RequestExecutionTests
{
    [Fact]
    public async Task RequestsUseDistinctDedicatedThreadsAndResumeOnTheirAssignedThread()
    {
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int started = 0;
        var threads = new System.Collections.Concurrent.ConcurrentBag<int>();
        var middleware = new ThreadPerRequestMiddleware(async ctx =>
        {
            Assert.False(Thread.CurrentThread.IsThreadPoolThread);
            int before = Environment.CurrentManagedThreadId;
            threads.Add(before);
            if (Interlocked.Increment(ref started) == 2) bothStarted.SetResult();
            await bothStarted.Task;
            await Task.Yield();
            Assert.Equal(before, Environment.CurrentManagedThreadId);
            Assert.Equal(before.ToString(), ctx.Response.Headers["X-Request-Thread"]);
        });
        var first = new DefaultHttpContext(); first.Request.Path = "/api/sales";
        var second = new DefaultHttpContext(); second.Request.Path = "/api/sales";
        await Task.WhenAll(middleware.InvokeAsync(first), middleware.InvokeAsync(second)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, threads.Distinct().Count());
    }

    [Fact]
    public async Task FailedRequestPropagatesItsExceptionAndDoesNotPreventFurtherRequests()
    {
        var middleware = new ThreadPerRequestMiddleware(ctx =>
            ctx.Request.Path == "/fail" ? Task.FromException(new InvalidOperationException("test")) : Task.CompletedTask);
        var failed = new DefaultHttpContext(); failed.Request.Path = "/fail";
        await Assert.ThrowsAsync<InvalidOperationException>(() => middleware.InvokeAsync(failed));
        await middleware.InvokeAsync(new DefaultHttpContext()).WaitAsync(TimeSpan.FromSeconds(5));
    }
}
