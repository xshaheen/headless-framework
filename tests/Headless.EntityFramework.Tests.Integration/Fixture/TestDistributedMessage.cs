namespace Tests.Fixture;

public sealed record TestDistributedMessage(string Text)
{
    public string UniqueId { get; } = Guid.NewGuid().ToString();

    public DateTimeOffset Timestamp { get; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public IDictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
}
