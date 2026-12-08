using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.UnitTests.RuntimeQueries;

/// <summary>
///     AB#8911: the cap of node reads - no take / take = limit / take = limit + 1 in each mode, with and without
///     DefaultTake, the abuse cases of the invariant (A1-A4, A6-A8; A5 paging is tested in the mesh adapter), the warning
///     once per execution and node, and the metric labels.
/// </summary>
public sealed class RuntimeReadCapPolicyTests : IDisposable
{
    private const string Tenant = "tenant-a";
    private const string CkType = "Test-1.0.0/Meter";
    private const string Node = "GetRtEntitiesByType@1";
    private const string Path = "PipelineExecution/GetRtEntitiesByType@1";

    private readonly CapturingLogger _logger = new();
    private readonly TestMeterFactory _meterFactory = new();
    private readonly RuntimeReadGuardOptions _options = new();
    private readonly RuntimeReadCapPolicy _policy;

    public RuntimeReadCapPolicyTests()
    {
        var guard = new RuntimeReadGuard(() => _options, new RuntimeReadGuardMetrics(_meterFactory), _logger,
            TimeProvider.System);
        _policy = new RuntimeReadCapPolicy(guard);
    }

    public void Dispose() => _meterFactory.Dispose();

    private static RuntimeReadCapDecision Decide(RuntimeReadGuardMode mode, int? take, int? defaultTake = null,
        int? maxResult = null, int maxTake = 1000) =>
        RuntimeReadCapPolicy.Decide(new RuntimeReadCapSettings(mode, maxTake, defaultTake, maxResult), take);

    // ---- Shipped defaults: Warn, no caps -> unchanged (results unchanged in Warn without options) ----

    [Theory]
    [InlineData(null)]
    [InlineData(5)]
    [InlineData(1000)]
    [InlineData(1001)]
    [InlineData(100000)]
    [InlineData(int.MaxValue)]
    public void Defaults_NeverChangeTheTake(int? take)
    {
        var decision = _policy.Apply(Tenant, CkType, Node, Path, take);

        Assert.Equal(RuntimeReadCapOutcome.Unchanged, decision.Outcome);
        Assert.Equal(take, decision.Take);
        Assert.Empty(_logger.Warnings);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1001)]
    [InlineData(int.MaxValue)]
    public void Off_IgnoresEveryCap(int? take)
    {
        var decision = Decide(RuntimeReadGuardMode.Off, take, defaultTake: 10, maxResult: 100);

        Assert.Equal(RuntimeReadCapOutcome.Unchanged, decision.Outcome);
        Assert.Equal(take, decision.Take);
    }

    // ---- Matrix: no take / take = max / take = max + 1, each mode, with and without DefaultTake ----

    [Theory]
    // mode, take, defaultTake, outcome, effective take
    [InlineData(RuntimeReadGuardMode.Warn, null, null, RuntimeReadCapOutcome.Unchanged, null)]
    [InlineData(RuntimeReadGuardMode.Warn, null, 50, RuntimeReadCapOutcome.Capped, 50)]
    [InlineData(RuntimeReadGuardMode.Warn, 100, null, RuntimeReadCapOutcome.Unchanged, 100)]
    [InlineData(RuntimeReadGuardMode.Warn, 100, 50, RuntimeReadCapOutcome.Unchanged, 100)]
    [InlineData(RuntimeReadGuardMode.Warn, 101, null, RuntimeReadCapOutcome.Capped, 100)]
    [InlineData(RuntimeReadGuardMode.Warn, 101, 50, RuntimeReadCapOutcome.Capped, 100)]
    [InlineData(RuntimeReadGuardMode.Enforce, null, null, RuntimeReadCapOutcome.Refused, null)]
    [InlineData(RuntimeReadGuardMode.Enforce, null, 50, RuntimeReadCapOutcome.Capped, 50)]
    [InlineData(RuntimeReadGuardMode.Enforce, 100, null, RuntimeReadCapOutcome.Unchanged, 100)]
    [InlineData(RuntimeReadGuardMode.Enforce, 100, 50, RuntimeReadCapOutcome.Unchanged, 100)]
    [InlineData(RuntimeReadGuardMode.Enforce, 101, null, RuntimeReadCapOutcome.Refused, null)]
    [InlineData(RuntimeReadGuardMode.Enforce, 101, 50, RuntimeReadCapOutcome.Refused, null)]
    public void Matrix_WithMaxResultTake100(RuntimeReadGuardMode mode, int? take, int? defaultTake,
        RuntimeReadCapOutcome outcome, int? effective)
    {
        var decision = Decide(mode, take, defaultTake, maxResult: 100);

        Assert.Equal(outcome, decision.Outcome);
        Assert.Equal(effective, decision.Take);
        if (outcome != RuntimeReadCapOutcome.Unchanged)
        {
            Assert.Equal(take == null ? defaultTake ?? 100 : 100, decision.Limit);
        }
    }

    [Theory]
    // Without MaxResultTake: Warn changes nothing above MaxTake; Enforce measures against MaxTake (the guard's bound).
    [InlineData(RuntimeReadGuardMode.Warn, 1000, RuntimeReadCapOutcome.Unchanged, 1000)]
    [InlineData(RuntimeReadGuardMode.Warn, 1001, RuntimeReadCapOutcome.Unchanged, 1001)]
    [InlineData(RuntimeReadGuardMode.Enforce, 1000, RuntimeReadCapOutcome.Unchanged, 1000)]
    [InlineData(RuntimeReadGuardMode.Enforce, 1001, RuntimeReadCapOutcome.Refused, null)]
    public void Matrix_WithoutMaxResultTake_EnforceUsesMaxTake(RuntimeReadGuardMode mode, int take,
        RuntimeReadCapOutcome outcome, int? effective)
    {
        var decision = Decide(mode, take);

        Assert.Equal(outcome, decision.Outcome);
        Assert.Equal(effective, decision.Take);
    }

    // ---- Abuse cases of the invariant ----

    [Fact]
    public void A1_TakeAboveMaxResultTake_WarnCapsEnforceRefuses()
    {
        Assert.Equal(500, Decide(RuntimeReadGuardMode.Warn, 50000, maxResult: 500).Take);
        Assert.Equal(RuntimeReadCapOutcome.Refused, Decide(RuntimeReadGuardMode.Enforce, 50000, maxResult: 500).Outcome);
    }

    [Theory]
    [InlineData(RuntimeReadGuardMode.Warn)]
    [InlineData(RuntimeReadGuardMode.Enforce)]
    public void A2_TakeZeroStaysZero(RuntimeReadGuardMode mode)
    {
        var decision = Decide(mode, 0, defaultTake: 10, maxResult: 100);

        Assert.Equal(RuntimeReadCapOutcome.Unchanged, decision.Outcome);
        Assert.Equal(0, decision.Take);
    }

    [Fact]
    public void A2_NegativeTake_CountsAsNoTake_NoBypass()
    {
        Assert.Equal(10, Decide(RuntimeReadGuardMode.Warn, -1, defaultTake: 10).Take);
        Assert.Equal(RuntimeReadCapOutcome.Refused, Decide(RuntimeReadGuardMode.Enforce, -5).Outcome);
    }

    [Fact]
    public void A3_IntMaxValue_CountsAsNoTake_NeverPassedThrough()
    {
        Assert.Equal(10, Decide(RuntimeReadGuardMode.Warn, int.MaxValue, defaultTake: 10).Take);
        Assert.Equal(RuntimeReadCapOutcome.Refused,
            Decide(RuntimeReadGuardMode.Enforce, int.MaxValue, maxResult: int.MaxValue).Outcome);
    }

    [Fact]
    public void A4_NullTake_GetsTheDefault()
    {
        var decision = Decide(RuntimeReadGuardMode.Warn, null, defaultTake: 250);

        Assert.Equal(RuntimeReadCapOutcome.Capped, decision.Outcome);
        Assert.Equal(250, decision.Take);
    }

    [Theory]
    [InlineData(RuntimeReadGuardMode.Warn)]
    [InlineData(RuntimeReadGuardMode.Enforce)]
    public void A6_DefaultAboveMaxResultTake_MaxResultTakeWins(RuntimeReadGuardMode mode)
    {
        var decision = Decide(mode, null, defaultTake: 5000, maxResult: 500);

        Assert.Equal(RuntimeReadCapOutcome.Capped, decision.Outcome);
        Assert.Equal(500, decision.Take);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void A7_CapBelowOne_IsUnset_AndLoggedOnce(int value)
    {
        _options.DefaultTake = value;
        _options.MaxResultTake = value;

        for (var i = 0; i < 3; i++)
        {
            var decision = _policy.Apply(Tenant, CkType, Node, Path, null);
            Assert.Equal(RuntimeReadCapOutcome.Unchanged, decision.Outcome);
            Assert.Null(decision.Take);
        }

        var configWarnings = _logger.Warnings.Where(w => w.EventId == RuntimeReadGuardEvents.InvalidConfiguration)
            .ToList();
        Assert.Equal(2, configWarnings.Count); // DefaultTake and MaxResultTake, each once
        Assert.Contains(configWarnings, w => Equals(w.State["Setting"], "DefaultTake"));
        Assert.Contains(configWarnings, w => Equals(w.State["Setting"], "MaxResultTake"));
    }

    [Theory]
    [InlineData("enforce,off")]
    [InlineData("2")]
    [InlineData("Enforce ")] // trimmed: valid
    [InlineData("")]
    public void A8_InvalidModeText_RunsAsWarn_NeverEnforceOrOff(string mode)
    {
        _options.Mode = mode;

        var decision = _policy.Apply(Tenant, CkType, Node, Path, null);

        if (mode.Trim() == "Enforce")
        {
            Assert.Equal(RuntimeReadCapOutcome.Refused, decision.Outcome);
        }
        else
        {
            Assert.Equal(RuntimeReadGuardMode.Warn, decision.Mode);
            Assert.Equal(RuntimeReadCapOutcome.Unchanged, decision.Outcome);
        }
    }

    // ---- Reporting ----

    [Fact]
    public void Capped_WarnsOncePerExecutionAndNode_CountsCapped()
    {
        _options.DefaultTake = 20;
        using var execution = RuntimeReadScope.BeginExecution(
            new RuntimeReadExecution(Tenant, "pipeline-1", null, "flow-1", "exec-1"));
        using (RuntimeReadScope.BeginNode(Node, Path, "0:PipelineExecution/0:GetRtEntitiesByType@1"))
        {
            for (var i = 0; i < 4; i++)
            {
                Assert.Equal(20, _policy.Apply(Tenant, CkType, Node, Path, null).Take);
            }
        }

        var warning = Assert.Single(_logger.Warnings);
        Assert.Equal(RuntimeReadCapEvents.CappedRead, warning.EventId);
        Assert.Equal(Node, warning.State["NodeType"]);
        Assert.Equal(CkType, warning.State["CkTypeId"]);
        Assert.Equal("null", warning.State["Take"]);
        Assert.Equal(20, warning.State["CappedTake"]);
        Assert.Equal(1, CollectCount(RuntimeReadCapPolicy.CappedModeLabel));
        Assert.Equal(0, CollectCount(RuntimeReadCapPolicy.RefusedModeLabel));
    }

    [Fact]
    public void Refused_WarnsAndCountsEnforceEveryTime()
    {
        _options.Mode = "Enforce";
        using var execution = RuntimeReadScope.BeginExecution(
            new RuntimeReadExecution(Tenant, "pipeline-1", null, "flow-1", "exec-1"));
        using (RuntimeReadScope.BeginNode(Node, Path, "0:PipelineExecution/0:GetRtEntitiesByType@1"))
        {
            Assert.Equal(RuntimeReadCapOutcome.Refused, _policy.Apply(Tenant, CkType, Node, Path, 5000).Outcome);
            Assert.Equal(RuntimeReadCapOutcome.Refused, _policy.Apply(Tenant, CkType, Node, Path, null).Outcome);
        }

        Assert.Equal(2, _logger.Warnings.Count(w => w.EventId == RuntimeReadCapEvents.RefusedRead));
        Assert.Equal(2, CollectCount(RuntimeReadCapPolicy.RefusedModeLabel));
    }

    private long CollectCount(string mode)
    {
        // The counter is observable: the first collection publishes new series as 0, the second the real value.
        var collections = new List<List<(long Value, Dictionary<string, object?> Tags)>>();
        List<(long, Dictionary<string, object?>)>? current = null;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == RuntimeReadGuardMetrics.UnboundedMetricName && _meterFactory.Owns(instrument.Meter))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            var dict = new Dictionary<string, object?>();
            foreach (var tag in tags)
            {
                dict[tag.Key] = tag.Value;
            }

            current!.Add((value, dict));
        });
        listener.Start();
        for (var i = 0; i < 2; i++)
        {
            current = new List<(long, Dictionary<string, object?>)>();
            listener.RecordObservableInstruments();
            collections.Add(current);
        }

        return collections[1]
            .Where(m => Equals(m.Tags["tenant"], Tenant) && Equals(m.Tags["ck_type"], CkType) &&
                        Equals(m.Tags["node_type"], Node) && Equals(m.Tags["mode"], mode))
            .Sum(m => m.Value);
    }

    private sealed class TestMeterFactory : IMeterFactory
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

    private sealed record LogEntry(LogLevel Level, EventId EventId, Dictionary<string, object?> State);

    private sealed class CapturingLogger : ILogger
    {
        private readonly List<LogEntry> _entries = new();

        public List<LogEntry> Warnings
        {
            get
            {
                lock (_entries)
                {
                    return _entries.Where(e => e.Level == LogLevel.Warning).ToList();
                }
            }
        }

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

            lock (_entries)
            {
                _entries.Add(new LogEntry(logLevel, eventId, dict));
            }
        }
    }
}
