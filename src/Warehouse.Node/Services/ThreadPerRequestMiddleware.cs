using System.Collections.Concurrent;

namespace Warehouse.Node.Services;

/// <summary>
/// Laboratory model: a bounded, dedicated thread pumps each request's async continuations.
/// REQUEST_EXECUTION_MODE=async restores ASP.NET Core's usual execution model.
/// </summary>
public sealed class ThreadPerRequestMiddleware(RequestDelegate next)
{
    private readonly SemaphoreSlim _slots = new(128, 128);

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Path == "/health") { await next(context); return; }
        await _slots.WaitAsync(context.RequestAborted);
        try
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var worker = new Thread(() =>
            {
                using var loop = new RequestSynchronizationContext();
                SynchronizationContext.SetSynchronizationContext(loop);
                try
                {
                    context.Response.Headers["X-Request-Thread"] = Environment.CurrentManagedThreadId.ToString();
                    Task request = next(context);
                    _ = request.ContinueWith(_ => loop.Complete(), CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    loop.Run();
                    request.GetAwaiter().GetResult();
                    completion.TrySetResult();
                }
                catch (Exception ex) { completion.TrySetException(ex); }
                finally { SynchronizationContext.SetSynchronizationContext(null); }
            }) { IsBackground = true, Name = "warehouse-request" };
            worker.Start();
            await completion.Task;
        }
        finally { _slots.Release(); }
    }

    private sealed class RequestSynchronizationContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _work = new();
        public override void Post(SendOrPostCallback callback, object? state) => _work.Add((callback, state));
        public void Complete() => _work.CompleteAdding();
        public void Run()
        {
            foreach (var (callback, state) in _work.GetConsumingEnumerable()) callback(state);
        }
        public void Dispose() => _work.Dispose();
    }
}
