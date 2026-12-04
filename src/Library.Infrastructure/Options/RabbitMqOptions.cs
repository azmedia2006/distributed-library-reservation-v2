using System.ComponentModel.DataAnnotations;

namespace Library.Infrastructure.Options;

public sealed class RabbitMqOptions
{
    public const string SectionName = "RabbitMQ";

    [Required]
    public string Host { get; set; } = "localhost";

    [Range(1, 65535)]
    public int Port { get; set; } = 5672;

    [Required]
    public string UserName { get; set; } = "guest";

    [Required]
    public string Password { get; set; } = "guest";

    [Range(1, 60)]
    public int ConnectionTimeoutSeconds { get; set; } = 3;

    [Range(1, 60)]
    public int PublishConfirmTimeoutSeconds { get; set; } = 5;

    [Range(0, 10)]
    public int MaxRetryCount { get; set; } = RabbitMqConstants.MaxRetryCount;
}
