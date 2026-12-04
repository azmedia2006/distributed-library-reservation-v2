using Library.Infrastructure;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Library.API.Health;

public sealed class RabbitMqHealthCheck(IMessagePublisher publisher) : IHealthCheck
{
    private readonly IMessagePublisher _publisher = publisher;

    public Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var connected = _publisher.CheckHealth();
        return Task.FromResult(connected
            ? HealthCheckResult.Healthy("RabbitMQ connection is open.")
            : HealthCheckResult.Degraded("RabbitMQ is temporarily disconnected."));
    }
}
