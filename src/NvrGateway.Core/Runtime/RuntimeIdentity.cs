namespace NvrGateway.Core;

public sealed class RuntimeIdentity
{
    public RuntimeIdentity()
    {
        InstanceId = Guid.NewGuid();
        StartedAt = DateTimeOffset.UtcNow;
    }

    public Guid InstanceId { get; }

    public DateTimeOffset StartedAt { get; }
}
