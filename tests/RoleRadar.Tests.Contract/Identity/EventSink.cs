using Microsoft.Extensions.Logging;

namespace RoleRadar.Tests.Contract.Identity;

/// <summary>One security event (ids 5001 to 5014) as the host logged it: id, name, and its structured properties.</summary>
internal sealed record SecurityEventRecord(int Id, string? Name, IReadOnlyDictionary<string, string?> Properties);

/// <summary>
/// Captures the security events of a contract host. Register it with <c>builder.Logging.AddProvider(sink)</c> in the host's configure
/// callback. Only events 5001 to 5014 are kept, and only their structured properties (never a rendered message).
/// </summary>
internal sealed class EventSink : ILoggerProvider
{
    private readonly object _gate = new();
    private readonly List<SecurityEventRecord> _events = [];

    public IReadOnlyList<SecurityEventRecord> Events
    {
        get
        {
            lock (_gate)
            {
                return [.. _events];
            }
        }
    }

    public IReadOnlyList<SecurityEventRecord> WithId(int id) => [.. Events.Where(e => e.Id == id)];

    public ILogger CreateLogger(string categoryName) => new Capture(this);

    public void Dispose()
    {
    }

    private void Add(SecurityEventRecord record)
    {
        lock (_gate)
        {
            _events.Add(record);
        }
    }

    private sealed class Capture(EventSink sink) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Id is < 5001 or > 5014)
            {
                return;
            }

            var properties = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (var pair in pairs.Where(p => p.Key != "{OriginalFormat}"))
                {
                    properties[pair.Key] = pair.Value?.ToString();
                }
            }

            sink.Add(new SecurityEventRecord(eventId.Id, eventId.Name, properties));
        }
    }
}
