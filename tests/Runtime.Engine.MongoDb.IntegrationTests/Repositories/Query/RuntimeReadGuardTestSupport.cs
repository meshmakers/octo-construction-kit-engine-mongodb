using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;

using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Repositories.Query;

/// <summary>
///     A runtime read guard for a test repository: captures its warnings and the measurements of
///     its effective-take histogram. Dispose it to detach the guard from the repository again.
/// </summary>
internal sealed class ReadGuardProbe : IDisposable
{
    private readonly TenantRepository? _repository;
    private readonly ProbeMeterFactory _meterFactory = new();
    private readonly MeterListener _listener = new();
    private readonly List<(long Value, Dictionary<string, object?> Tags)> _effectiveTakes = new();
    private long _unboundedReads;
    private readonly List<(LogLevel Level, EventId EventId, Dictionary<string, object?> State)> _entries = new();

    public ReadGuardProbe(RuntimeReadGuardOptions options, TenantRepository? repository = null)
    {
        Guard = new RuntimeReadGuard(() => options, new RuntimeReadGuardMetrics(_meterFactory), new ProbeLogger(this),
            TimeProvider.System);
        _repository = repository;
        if (repository != null)
        {
            repository.ReadGuard = Guard;
        }

        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Name is (RuntimeReadGuardMetrics.EffectiveTakeMetricName
                    or RuntimeReadGuardMetrics.UnboundedMetricName) &&
                _meterFactory.Owns(instrument.Meter))
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (instrument.Name == RuntimeReadGuardMetrics.UnboundedMetricName)
            {
                Interlocked.Add(ref _unboundedReads, value);
                return;
            }

            var dict = new Dictionary<string, object?>();
            foreach (var tag in tags)
            {
                dict[tag.Key] = tag.Value;
            }

            lock (_effectiveTakes)
            {
                _effectiveTakes.Add((value, dict));
            }
        });
        _listener.Start();
    }

    public RuntimeReadGuard Guard { get; }

    /// <summary>The state of every unbounded-read warning, in order.</summary>
    public List<Dictionary<string, object?>> UnboundedWarnings
    {
        get
        {
            lock (_entries)
            {
                return _entries.Where(e => e.Level == LogLevel.Warning && e.EventId == RuntimeReadGuardEvents.UnboundedRead)
                    .Select(e => e.State).ToList();
            }
        }
    }

    /// <summary>The value of the unbounded-read counter over all series.</summary>
    public long UnboundedReads()
    {
        // A new series reports 0 at its first collection and its value from the next one.
        _listener.RecordObservableInstruments();
        Interlocked.Exchange(ref _unboundedReads, 0);
        _listener.RecordObservableInstruments();
        return Interlocked.Read(ref _unboundedReads);
    }

    /// <summary>Every warning.</summary>
    public int WarningCount
    {
        get
        {
            lock (_entries)
            {
                return _entries.Count(e => e.Level == LogLevel.Warning);
            }
        }
    }

    /// <summary>The state of every warning with <paramref name="eventId" />, in order.</summary>
    public List<Dictionary<string, object?>> WarningsOf(EventId eventId)
    {
        lock (_entries)
        {
            return _entries.Where(e => e.Level == LogLevel.Warning && e.EventId == eventId).Select(e => e.State)
                .ToList();
        }
    }

    /// <summary>The recorded effective sizes of large bounded batches, in order.</summary>
    public List<(long Value, Dictionary<string, object?> Tags)> EffectiveTakes
    {
        get
        {
            lock (_effectiveTakes)
            {
                return _effectiveTakes.ToList();
            }
        }
    }

    public void Dispose()
    {
        if (_repository != null && ReferenceEquals(_repository.ReadGuard, Guard))
        {
            _repository.ReadGuard = null;
        }

        _listener.Dispose();
        _meterFactory.Dispose();
    }

    public static IDisposable Execution() =>
        RuntimeReadScope.BeginExecution(new RuntimeReadExecution("t", "pipeline-1", "Read pipeline", "flow-1",
            Guid.NewGuid().ToString()));

    public static IDisposable Node(string nodeType, int index) =>
        RuntimeReadScope.BeginNode(nodeType, nodeType, $"{index}:{nodeType}");

    private sealed class ProbeLogger(ReadGuardProbe probe) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var dict = new Dictionary<string, object?>();
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (var pair in pairs)
                {
                    dict[pair.Key] = pair.Value;
                }
            }

            lock (probe._entries)
            {
                probe._entries.Add((logLevel, eventId, dict));
            }
        }
    }

    private sealed class ProbeMeterFactory : IMeterFactory
    {
        private readonly ConcurrentBag<Meter> _meters = new();

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options.Name, options.Version, options.Tags, this);
            _meters.Add(meter);
            return meter;
        }

        public bool Owns(Meter meter) => _meters.Contains(meter);

        public void Dispose()
        {
            foreach (var meter in _meters)
            {
                meter.Dispose();
            }
        }
    }
}
