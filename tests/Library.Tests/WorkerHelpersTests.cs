using System.Text;
using Library.Infrastructure;
using RabbitMQ.Client;

namespace Library.Tests;

public class WorkerHelpersTests
{
    [Fact]
    public void GetRetryCount_HandlesNullAndVariousHeaderTypes()
    {
        Assert.Equal(0, Library.Worker.Worker.GetRetryCount(null));
        Assert.Equal(0, Library.Worker.Worker.GetRetryCount(new StubBasicProperties()));
        Assert.Equal(2, Library.Worker.Worker.GetRetryCount(WithRetryHeader(2)));
        Assert.Equal(3, Library.Worker.Worker.GetRetryCount(WithRetryHeader(3L)));
        Assert.Equal(1, Library.Worker.Worker.GetRetryCount(WithRetryHeader((byte)1)));
        Assert.Equal(2, Library.Worker.Worker.GetRetryCount(WithRetryHeader(Encoding.UTF8.GetBytes("2"))));
        Assert.Equal(3, Library.Worker.Worker.GetRetryCount(WithRetryHeader("3")));
    }

    [Fact]
    public void AuditMessageHelper_ClampMessage_EnforcesMaxLength()
    {
        var longText = new string('x', 900);
        var clamped = AuditMessageHelper.ClampMessage(longText);

        Assert.Equal(AuditMessageHelper.DefaultMaxAuditMessageLength, clamped.Length);
        Assert.EndsWith("...", clamped);
    }

    [Fact]
    public void AuditMessageHelper_SanitizeCorrelationId_StripsUnsafeCharsAndClamps()
    {
        var raw = "  trace:123_abc-def.456'\"<script>alert(1)</script>" + new string('Z', 100);
        var sanitized = AuditMessageHelper.SanitizeCorrelationId(raw);

        Assert.Equal(AuditMessageHelper.MaxCorrelationIdLength, sanitized.Length);
        Assert.StartsWith("trace:123_abc-def.456scriptalert1script", sanitized);
        Assert.DoesNotContain("'", sanitized);
        Assert.DoesNotContain("\"", sanitized);
        Assert.DoesNotContain("<", sanitized);

        var emptyFallback = AuditMessageHelper.SanitizeCorrelationId("   !@#$%^&*()   ");
        Assert.Equal(32, emptyFallback.Length);
    }

    private static IBasicProperties WithRetryHeader(object value) =>
        new StubBasicProperties
        {
            Headers = new Dictionary<string, object>
            {
                [RabbitMqConstants.RetryHeaderName] = value
            }
        };

    private sealed class StubBasicProperties : IBasicProperties
    {
        public string? AppId { get; set; }
        public string? ClusterId { get; set; }
        public string? ContentEncoding { get; set; }
        public string? ContentType { get; set; }
        public string? CorrelationId { get; set; }
        public byte DeliveryMode { get; set; }
        public string? Expiration { get; set; }
        public IDictionary<string, object>? Headers { get; set; }
        public string? MessageId { get; set; }
        public bool Persistent { get; set; }
        public byte Priority { get; set; }
        public string? ReplyTo { get; set; }
        public PublicationAddress? ReplyToAddress { get; set; }
        public AmqpTimestamp Timestamp { get; set; }
        public string? Type { get; set; }
        public string? UserId { get; set; }
        public ushort ProtocolClassId => 60;
        public string ProtocolClassName => "basic";
        public void ClearAppId() => AppId = null;
        public void ClearClusterId() => ClusterId = null;
        public void ClearContentEncoding() => ContentEncoding = null;
        public void ClearContentType() => ContentType = null;
        public void ClearCorrelationId() => CorrelationId = null;
        public void ClearDeliveryMode() => DeliveryMode = 0;
        public void ClearExpiration() => Expiration = null;
        public void ClearHeaders() => Headers = null;
        public void ClearMessageId() => MessageId = null;
        public void ClearPriority() => Priority = 0;
        public void ClearReplyTo() => ReplyTo = null;
        public void ClearTimestamp() => Timestamp = default;
        public void ClearType() => Type = null;
        public void ClearUserId() => UserId = null;
        public bool IsAppIdPresent() => AppId is not null;
        public bool IsClusterIdPresent() => ClusterId is not null;
        public bool IsContentEncodingPresent() => ContentEncoding is not null;
        public bool IsContentTypePresent() => ContentType is not null;
        public bool IsCorrelationIdPresent() => CorrelationId is not null;
        public bool IsDeliveryModePresent() => DeliveryMode != 0;
        public bool IsExpirationPresent() => Expiration is not null;
        public bool IsHeadersPresent() => Headers is not null;
        public bool IsMessageIdPresent() => MessageId is not null;
        public bool IsPriorityPresent() => Priority != 0;
        public bool IsReplyToPresent() => ReplyTo is not null;
        public bool IsTimestampPresent() => Timestamp.UnixTime != 0;
        public bool IsTypePresent() => Type is not null;
        public bool IsUserIdPresent() => UserId is not null;
    }
}
