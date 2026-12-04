using Library.Infrastructure.Options;
using RabbitMQ.Client;

namespace Library.Infrastructure.Messaging;

public static class RabbitMqTopology
{
    public static ConnectionFactory CreateConnectionFactory(
        RabbitMqOptions options,
        bool automaticRecovery = false)
    {
        var connectTimeout = TimeSpan.FromSeconds(options.ConnectionTimeoutSeconds);
        var continuationTimeout = TimeSpan.FromSeconds(options.PublishConfirmTimeoutSeconds);

        return new ConnectionFactory
        {
            HostName = options.Host,
            Port = options.Port,
            UserName = options.UserName,
            Password = options.Password,
            DispatchConsumersAsync = true,
            AutomaticRecoveryEnabled = automaticRecovery,
            RequestedConnectionTimeout = connectTimeout,
            SocketReadTimeout = connectTimeout,
            SocketWriteTimeout = connectTimeout,
            HandshakeContinuationTimeout = connectTimeout,
            ContinuationTimeout = continuationTimeout
        };
    }

    public static void EnsureDeclared(IModel channel)
    {
        // Dead Letter Exchange & Dead Letter Queue
        channel.ExchangeDeclare(
            exchange: RabbitMqConstants.DeadLetterExchangeName,
            type: ExchangeType.Direct,
            durable: true,
            autoDelete: false);

        channel.QueueDeclare(
            queue: RabbitMqConstants.DeadLetterQueueName,
            durable: true,
            exclusive: false,
            autoDelete: false);

        channel.QueueBind(
            queue: RabbitMqConstants.DeadLetterQueueName,
            exchange: RabbitMqConstants.DeadLetterExchangeName,
            routingKey: RabbitMqConstants.DeadLetterRoutingKey);

        // Main Direct Exchange & Reservation Queue configured with DLX
        channel.ExchangeDeclare(
            exchange: RabbitMqConstants.ExchangeName,
            type: ExchangeType.Direct,
            durable: true,
            autoDelete: false);

        var queueArgs = new Dictionary<string, object>
        {
            ["x-dead-letter-exchange"] = RabbitMqConstants.DeadLetterExchangeName,
            ["x-dead-letter-routing-key"] = RabbitMqConstants.DeadLetterRoutingKey
        };

        channel.QueueDeclare(
            queue: RabbitMqConstants.ReservationQueueName,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: queueArgs);

        channel.QueueBind(
            queue: RabbitMqConstants.ReservationQueueName,
            exchange: RabbitMqConstants.ExchangeName,
            routingKey: RabbitMqConstants.ReservationRoutingKey);
    }
}
