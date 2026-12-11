using Consul;
using Warehouse.Node.Models;

namespace Warehouse.Node.Services;

/// <summary>Restores registration after Consul restarts or reaps a temporarily unhealthy service.</summary>
public sealed class ConsulRegistrationHostedService(
    IConsulClient consul,
    NodeOptions options,
    ILogger<ConsulRegistrationHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.EnableConsul) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var services = await consul.Agent.Services(stoppingToken);
                if (!services.Response.ContainsKey(options.NodeId))
                {
                    await consul.Agent.ServiceRegister(new AgentServiceRegistration
                    {
                        ID = options.NodeId,
                        Name = "warehouse-node",
                        Address = options.ServiceHost,
                        Port = options.ServicePort,
                        Tags = [$"shard:{options.ShardId}", $"node:{options.NodeId}"],
                        Check = new AgentServiceCheck
                        {
                            HTTP = $"http://{options.ServiceHost}:{options.ServicePort}/health",
                            Interval = TimeSpan.FromSeconds(5),
                            Timeout = TimeSpan.FromSeconds(3),
                            DeregisterCriticalServiceAfter = TimeSpan.FromMinutes(1)
                        }
                    }, stoppingToken);
                    logger.LogInformation("Registered {NodeId} (shard {ShardId}) in Consul.", options.NodeId, options.ShardId);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Consul registration check failed for {NodeId}; retrying.", options.NodeId);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (!options.EnableConsul) return;
        try { await consul.Agent.ServiceDeregister(options.NodeId, cancellationToken); }
        catch (Exception ex) { logger.LogWarning(ex, "Could not deregister {NodeId}.", options.NodeId); }
    }
}
