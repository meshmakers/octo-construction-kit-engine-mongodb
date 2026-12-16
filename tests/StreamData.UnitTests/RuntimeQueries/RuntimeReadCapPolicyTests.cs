using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using FakeItEasy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.UnitTests.RuntimeQueries;

/// <summary>
///     AB#8911: the cap of node reads - no take / take = limit / take = limit + 1 in each mode, with and without
///     DefaultTake, the abuse cases of the invariant (A1-A4, A6-A8; A5 paging is tested in the mesh adapter), the warning
///     once per execution and node, and the metric labels. DefaultTake bounded by the effective maximum (with
///     the startup report), an unbindable section failing closed in Enforce, one options read per decision and the
///     throttle of capped reads outside an execution.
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
        // The only warning the defaults may log is the dry-run signal (Warn without caps changes no read).
        Assert.All(_logger.Warnings, w => Assert.Equal(RuntimeReadCapEvents.WouldRefuseRead, w.EventId));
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

    // ---- DefaultTake bounded by the effective maximum ----

    [Theory]
    // mode, take, defaultTake, maxResult, outcome, effective take
    [InlineData(RuntimeReadGuardMode.Enforce, null, 5000, null, RuntimeReadCapOutcome.Capped, 1000)]
    [InlineData(RuntimeReadGuardMode.Enforce, 5000, 5000, null, RuntimeReadCapOutcome.Refused, null)]
    [InlineData(RuntimeReadGuardMode.Enforce, 1000, 5000, null, RuntimeReadCapOutcome.Unchanged, 1000)]
    [InlineData(RuntimeReadGuardMode.Enforce, null, 50000, 5000, RuntimeReadCapOutcome.Capped, 5000)]
    [InlineData(RuntimeReadGuardMode.Enforce, null, 500, null, RuntimeReadCapOutcome.Capped, 500)]
    // Warn without MaxResultTake has no maximum: the default stays (Warn unchanged).
    [InlineData(RuntimeReadGuardMode.Warn, null, 5000, null, RuntimeReadCapOutcome.Capped, 5000)]
    public void DefaultTake_IsBoundedByTheEffectiveMaximum_SameBoundAsAnExplicitTake(RuntimeReadGuardMode mode,
        int? take, int defaultTake, int? maxResult, RuntimeReadCapOutcome outcome, int? effective)
    {
        var decision = Decide(mode, take, defaultTake, maxResult);

        Assert.Equal(outcome, decision.Outcome);
        Assert.Equal(effective, decision.Take);
    }

    [Fact]
    public void DefaultTakeAboveTheMaximum_IsReportedAtStartup_OnceAndBounded()
    {
        var options = new RuntimeReadGuardOptions { Mode = "Enforce", DefaultTake = 5000 };
        var logger = new CapturingLogger();

        // Constructing the guard is the host's startup: the warning is there before the first read.
        var policy = new RuntimeReadCapPolicy(new RuntimeReadGuard(() => options,
            new RuntimeReadGuardMetrics(_meterFactory), logger, TimeProvider.System));

        var startup = Assert.Single(logger.Warnings);
        Assert.Equal(RuntimeReadGuardEvents.InvalidConfiguration, startup.EventId);
        Assert.Equal(5000, startup.State["DefaultTake"]);
        Assert.Equal(1000, startup.State["EffectiveMaximum"]);
        Assert.Equal("MaxTake", startup.State["Bound"]);

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(1000, policy.Apply(Tenant, CkType, Node, Path, null).Take);
        }

        Assert.Single(logger.Warnings, w => w.EventId == RuntimeReadGuardEvents.InvalidConfiguration);
    }

    [Fact]
    public void DefaultTakeAboveMaxResultTake_IsReportedAtStartup_InWarnToo()
    {
        var options = new RuntimeReadGuardOptions { DefaultTake = 5000, MaxResultTake = 500 };
        var logger = new CapturingLogger();

        _ = new RuntimeReadGuard(() => options, new RuntimeReadGuardMetrics(_meterFactory), logger,
            TimeProvider.System);

        var startup = Assert.Single(logger.Warnings);
        Assert.Equal(500, startup.State["EffectiveMaximum"]);
        Assert.Equal("MaxResultTake", startup.State["Bound"]);
    }

    [Theory]
    [InlineData("Off")]
    [InlineData("Warn")]
    public void DefaultTakeAboveMaxTake_WithoutMaxResultTake_IsNoConfigurationErrorInOffOrWarn(string mode)
    {
        var options = new RuntimeReadGuardOptions { Mode = mode, DefaultTake = 5000 };
        var logger = new CapturingLogger();

        _ = new RuntimeReadGuard(() => options, new RuntimeReadGuardMetrics(_meterFactory), logger,
            TimeProvider.System);

        Assert.DoesNotContain(logger.Warnings, w => w.EventId == RuntimeReadGuardEvents.InvalidConfiguration);
    }

    // ---- A section that cannot be bound fails closed in Enforce ----

    private static readonly Func<RuntimeReadGuardOptions> Unbindable = () =>
        throw new InvalidOperationException("Failed to convert configuration value '250.5' at " +
                                            "'RuntimeReadGuard:DefaultTake' to type 'System.Nullable`1[System.Int32]'.");

    private RuntimeReadCapPolicy PolicyWithRaw(Func<RuntimeReadGuardOptions> options,
        Dictionary<string, string?>? raw, CapturingLogger logger) =>
        new(new RuntimeReadGuard(options, new RuntimeReadGuardMetrics(_meterFactory), logger, TimeProvider.System,
            raw is null ? null : key => raw.GetValueOrDefault(key)));

    [Theory]
    [InlineData(null)]
    [InlineData(1001)]
    [InlineData(5000)]
    [InlineData(int.MaxValue)]
    public void UnbindableSection_Enforce_RefusesReadsWithoutTakeOrAboveTheBound_NeverWarn(int? take)
    {
        var logger = new CapturingLogger();
        var policy = PolicyWithRaw(Unbindable, new Dictionary<string, string?> { ["Mode"] = "Enforce" }, logger);

        var decision = policy.Apply(Tenant, CkType, Node, Path, take);

        Assert.Equal(RuntimeReadGuardMode.Enforce, decision.Mode);
        Assert.Equal(RuntimeReadCapOutcome.Refused, decision.Outcome);
        Assert.Null(decision.Take);
        Assert.Equal(1000, decision.Limit);
        var error = Assert.Single(logger.Errors);
        Assert.Equal(RuntimeReadGuardEvents.InvalidConfiguration, error.EventId);
        Assert.Equal(1000, error.State["FallbackMaxTake"]);
    }

    [Fact]
    public void UnbindableSection_Enforce_RunsBoundedReads_AndLogsTheErrorOnce()
    {
        var logger = new CapturingLogger();
        var policy = PolicyWithRaw(Unbindable, new Dictionary<string, string?> { ["Mode"] = " enforce " }, logger);

        for (var i = 0; i < 3; i++)
        {
            var decision = policy.Apply(Tenant, CkType, Node, Path, 1000);
            Assert.Equal(RuntimeReadCapOutcome.Unchanged, decision.Outcome);
            Assert.Equal(1000, decision.Take);
        }

        Assert.Single(logger.Errors);
        Assert.DoesNotContain(logger.Warnings, w => w.EventId == RuntimeReadGuardEvents.InvalidConfiguration);
    }

    [Theory]
    // raw MaxTake, effective bound: a valid raw MaxTake of at most 1000 is used, anything else is 1000.
    [InlineData("500", 500)]
    [InlineData(" 1 ", 1)]
    [InlineData("1000", 1000)]
    [InlineData("5000", 1000)]
    [InlineData("0", 1000)]
    [InlineData("-5", 1000)]
    [InlineData("250.5", 1000)]
    [InlineData("abc", 1000)]
    [InlineData("3000000000", 1000)]
    [InlineData(null, 1000)]
    public void UnbindableSection_Enforce_UsesTheRawMaxTakeOnlyWhenValidAndAtMost1000(string? rawMaxTake,
        int bound)
    {
        var logger = new CapturingLogger();
        var policy = PolicyWithRaw(Unbindable,
            new Dictionary<string, string?> { ["Mode"] = "Enforce", ["MaxTake"] = rawMaxTake }, logger);

        Assert.Equal(RuntimeReadCapOutcome.Unchanged, policy.Apply(Tenant, CkType, Node, Path, bound).Outcome);
        var above = policy.Apply(Tenant, CkType, Node, Path, bound + 1);
        Assert.Equal(RuntimeReadCapOutcome.Refused, above.Outcome);
        Assert.Equal(bound, above.Limit);
    }

    [Theory]
    [InlineData("Warn")]
    [InlineData("Off")]
    [InlineData("nonsense")]
    [InlineData(null)]
    public void UnbindableSection_NotEnforce_RunsAsWarnWithoutCaps_AsBefore(string? rawMode)
    {
        var logger = new CapturingLogger();
        var policy = PolicyWithRaw(Unbindable, new Dictionary<string, string?> { ["Mode"] = rawMode }, logger);

        var decision = policy.Apply(Tenant, CkType, Node, Path, null);

        Assert.Equal(RuntimeReadGuardMode.Warn, decision.Mode);
        Assert.Equal(RuntimeReadCapOutcome.Unchanged, decision.Outcome);
        Assert.Empty(logger.Errors);
        Assert.Single(logger.Warnings, w => w.EventId == RuntimeReadGuardEvents.InvalidConfiguration);
    }

    [Fact]
    public void UnbindableSection_WithoutRawReader_RunsAsWarn_AsBefore()
    {
        var logger = new CapturingLogger();
        var policy = PolicyWithRaw(Unbindable, null, logger);

        Assert.Equal(RuntimeReadGuardMode.Warn, policy.Apply(Tenant, CkType, Node, Path, null).Mode);
    }

    [Fact]
    public void UnbindableSection_RawReaderThrows_RunsAsWarn_NeverThrows()
    {
        var logger = new CapturingLogger();
        var policy = new RuntimeReadCapPolicy(new RuntimeReadGuard(Unbindable,
            new RuntimeReadGuardMetrics(_meterFactory), logger, TimeProvider.System,
            _ => throw new InvalidOperationException("configuration down")));

        Assert.Equal(RuntimeReadGuardMode.Warn, policy.Apply(Tenant, CkType, Node, Path, null).Mode);
    }

    [Fact]
    public void UnbindableSection_HotReload_TheNextDecisionUsesTheValidSectionAgain()
    {
        var logger = new CapturingLogger();
        var valid = new RuntimeReadGuardOptions { Mode = "Enforce", DefaultTake = 200 };
        var broken = true;
        var policy = PolicyWithRaw(() => broken ? Unbindable() : valid,
            new Dictionary<string, string?> { ["Mode"] = "Enforce" }, logger);

        Assert.Equal(RuntimeReadCapOutcome.Refused, policy.Apply(Tenant, CkType, Node, Path, null).Outcome);

        broken = false;
        var decision = policy.Apply(Tenant, CkType, Node, Path, null);
        Assert.Equal(RuntimeReadCapOutcome.Capped, decision.Outcome);
        Assert.Equal(200, decision.Take);
    }

    [Fact]
    public void UnbindableSection_RealConfigurationBinding_Enforce_FailsClosed()
    {
        // The host's binding: a fractional DefaultTake and a MaxResultTake above int.MaxValue make Bind throw.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RuntimeReadGuard:Mode"] = "Enforce",
            ["RuntimeReadGuard:MaxTake"] = "800",
            ["RuntimeReadGuard:DefaultTake"] = "250.5",
            ["RuntimeReadGuard:MaxResultTake"] = "3000000000"
        }).Build();
        var monitor = A.Fake<IOptionsMonitor<RuntimeReadGuardOptions>>();
        A.CallTo(() => monitor.CurrentValue).ReturnsLazily(() =>
        {
            var options = new RuntimeReadGuardOptions();
            configuration.GetSection(RuntimeReadGuardOptions.SectionName).Bind(options);
            return options;
        });

        var guard = new RuntimeReadGuard(monitor, new RuntimeReadGuardMetrics(_meterFactory),
            NullLogger<RuntimeReadGuard>.Instance, configuration);

        Assert.Throws<InvalidOperationException>(() => monitor.CurrentValue);
        var settings = guard.ResolveCapSettings();
        Assert.Equal(RuntimeReadGuardMode.Enforce, settings.Mode);
        Assert.Equal(800, settings.MaxTake);
        Assert.Null(settings.DefaultTake);
        Assert.Null(settings.MaxResultTake);
    }

    // ---- One options read per decision ----

    [Theory]
    [InlineData(null)]
    [InlineData(500)]
    [InlineData(5000)]
    public void Apply_ReadsTheOptionsOncePerDecision(int? take)
    {
        var reads = 0;
        var options = new RuntimeReadGuardOptions { Mode = "Enforce", DefaultTake = 100, MaxResultTake = 1000 };
        var policy = new RuntimeReadCapPolicy(new RuntimeReadGuard(() =>
        {
            reads++;
            return options;
        }, new RuntimeReadGuardMetrics(_meterFactory), new CapturingLogger(), TimeProvider.System));
        reads = 0; // the startup validation

        policy.Apply(Tenant, CkType, Node, Path, take);

        Assert.Equal(1, reads);
    }

    [Fact]
    public void Apply_ConfigChangeBetweenReads_CannotMixModeAndCaps()
    {
        // Each read of the options returns the next snapshot. With two reads per decision the mode of one snapshot
        // and the caps of the next would mix (Enforce from the first, no cap from the second, or the reverse).
        var snapshots = new Queue<RuntimeReadGuardOptions>([
            new RuntimeReadGuardOptions(), // startup validation
            new RuntimeReadGuardOptions { Mode = "Enforce", MaxResultTake = 10 },
            new RuntimeReadGuardOptions { Mode = "Warn" }
        ]);
        var policy = new RuntimeReadCapPolicy(new RuntimeReadGuard(() => snapshots.Dequeue(),
            new RuntimeReadGuardMetrics(_meterFactory), new CapturingLogger(), TimeProvider.System));

        var decision = policy.Apply(Tenant, CkType, Node, Path, 50);

        Assert.Equal(RuntimeReadGuardMode.Enforce, decision.Mode);
        Assert.Equal(RuntimeReadCapOutcome.Refused, decision.Outcome);
        Assert.Equal(10, decision.Limit);
        Assert.Single(snapshots); // exactly one snapshot read
    }

    // ---- Capped reads outside an execution are throttled per tenant, CK type and hour ----

    [Fact]
    public void Capped_OutsideAnExecution_WarnsAndCountsOncePerTenantCkTypeAndHour()
    {
        var time = new ManualTimeProvider();
        var logger = new CapturingLogger();
        var options = new RuntimeReadGuardOptions { DefaultTake = 20 };
        var guard = new RuntimeReadGuard(() => options, new RuntimeReadGuardMetrics(_meterFactory), logger, time);
        var policy = new RuntimeReadCapPolicy(guard);

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(20, policy.Apply(Tenant, CkType, Node, Path, null).Take);
        }

        Assert.Single(logger.Warnings, w => w.EventId == RuntimeReadCapEvents.CappedRead);
        Assert.Equal(1, CollectCount(RuntimeReadCapPolicy.CappedModeLabel));

        // Another CK type and another tenant are reported on their own.
        policy.Apply(Tenant, "Test-1.0.0/Other", Node, Path, null);
        policy.Apply("tenant-b", CkType, Node, Path, null);
        Assert.Equal(3, logger.Warnings.Count(w => w.EventId == RuntimeReadCapEvents.CappedRead));

        // Within the hour nothing more, after it once again.
        time.Advance(TimeSpan.FromMinutes(59));
        policy.Apply(Tenant, CkType, Node, Path, null);
        Assert.Equal(3, logger.Warnings.Count(w => w.EventId == RuntimeReadCapEvents.CappedRead));
        time.Advance(TimeSpan.FromMinutes(1));
        policy.Apply(Tenant, CkType, Node, Path, null);
        Assert.Equal(4, logger.Warnings.Count(w => w.EventId == RuntimeReadCapEvents.CappedRead));
        Assert.Equal(2, CollectCount(RuntimeReadCapPolicy.CappedModeLabel));
    }

    [Fact]
    public void Capped_OutsideAnExecution_ThrottleIsIndependentOfTheUnboundedReadThrottle_AndForgottenPerTenant()
    {
        var time = new ManualTimeProvider();
        var logger = new CapturingLogger();
        var options = new RuntimeReadGuardOptions { DefaultTake = 20 };
        var guard = new RuntimeReadGuard(() => options, new RuntimeReadGuardMetrics(_meterFactory), logger, time);
        var policy = new RuntimeReadCapPolicy(guard);

        // The guard's own unknown-caller report of the same tenant and CK type does not swallow the cap's warning.
        guard.Observe(Tenant, "ByType", CkType, null, null, 5000);
        policy.Apply(Tenant, CkType, Node, Path, null);
        Assert.Single(logger.Warnings, w => w.EventId == RuntimeReadGuardEvents.UnboundedRead);
        Assert.Single(logger.Warnings, w => w.EventId == RuntimeReadCapEvents.CappedRead);

        guard.ForgetTenant(Tenant);
        policy.Apply(Tenant, CkType, Node, Path, null);
        Assert.Equal(2, logger.Warnings.Count(w => w.EventId == RuntimeReadCapEvents.CappedRead));
    }

    // ---- Dry run of Enforce in Warn: reads Enforce would refuse (event 41005, mode=would_refuse) ----

    [Theory]
    // take, maxResult, enforce limit: no take and no DefaultTake
    [InlineData(null, null, 1000)]
    [InlineData(-1, null, 1000)]
    [InlineData(int.MaxValue, null, 1000)]
    [InlineData(null, 5000, 5000)]
    public void DryRun_NoTakeNoDefault_WouldBeRefused_ReadUnchanged(int? take, int? maxResult, int enforceLimit)
    {
        var decision = Decide(RuntimeReadGuardMode.Warn, take, maxResult: maxResult);

        Assert.True(decision.WouldRefuseInEnforce);
        Assert.Equal(enforceLimit, decision.EnforceLimit);
        Assert.Equal(RuntimeReadCapOutcome.Unchanged, decision.Outcome);
        Assert.Equal(take, decision.Take);
        Assert.Equal(RuntimeReadCapOutcome.Refused,
            Decide(RuntimeReadGuardMode.Enforce, take, maxResult: maxResult).Outcome);
    }

    [Theory]
    // take, defaultTake, maxResult, Warn outcome, Warn take, enforce limit
    [InlineData(1001, null, null, RuntimeReadCapOutcome.Unchanged, 1001, 1000)]
    [InlineData(50000, null, null, RuntimeReadCapOutcome.Unchanged, 50000, 1000)]
    [InlineData(5001, 1000, 5000, RuntimeReadCapOutcome.Capped, 5000, 5000)]
    [InlineData(50000, 1000, 5000, RuntimeReadCapOutcome.Capped, 5000, 5000)]
    [InlineData(101, null, 100, RuntimeReadCapOutcome.Capped, 100, 100)]
    public void DryRun_TakeAboveTheEnforceLimit_WouldBeRefused_ReadAsToday(int take, int? defaultTake,
        int? maxResult, RuntimeReadCapOutcome warnOutcome, int warnTake, int enforceLimit)
    {
        var decision = Decide(RuntimeReadGuardMode.Warn, take, defaultTake, maxResult);

        Assert.True(decision.WouldRefuseInEnforce);
        Assert.Equal(enforceLimit, decision.EnforceLimit);
        Assert.Equal(warnOutcome, decision.Outcome);
        Assert.Equal(warnTake, decision.Take);
        Assert.Equal(RuntimeReadCapOutcome.Refused,
            Decide(RuntimeReadGuardMode.Enforce, take, defaultTake, maxResult).Outcome);
    }

    [Theory]
    // mode, take, defaultTake, maxResult: Enforce would not refuse, or the mode is not Warn
    [InlineData(RuntimeReadGuardMode.Off, null, null, null)]
    [InlineData(RuntimeReadGuardMode.Off, 50000, null, 5000)]
    [InlineData(RuntimeReadGuardMode.Enforce, null, null, null)]
    [InlineData(RuntimeReadGuardMode.Enforce, 50000, 1000, 5000)]
    [InlineData(RuntimeReadGuardMode.Warn, null, 1000, 5000)]
    [InlineData(RuntimeReadGuardMode.Warn, null, 5000, null)]
    [InlineData(RuntimeReadGuardMode.Warn, -1, 1000, null)]
    [InlineData(RuntimeReadGuardMode.Warn, 5000, 1000, 5000)]
    [InlineData(RuntimeReadGuardMode.Warn, 1000, null, null)]
    [InlineData(RuntimeReadGuardMode.Warn, 0, null, null)]
    [InlineData(RuntimeReadGuardMode.Warn, 0, null, 5000)]
    public void DryRun_NoSignal_WhereEnforceWouldNotRefuse(RuntimeReadGuardMode mode, int? take, int? defaultTake,
        int? maxResult)
    {
        var decision = Decide(mode, take, defaultTake, maxResult);

        Assert.False(decision.WouldRefuseInEnforce);
        Assert.Null(decision.EnforceLimit);
        if (mode == RuntimeReadGuardMode.Warn)
        {
            Assert.NotEqual(RuntimeReadCapOutcome.Refused,
                Decide(RuntimeReadGuardMode.Enforce, take, defaultTake, maxResult).Outcome);
        }
    }

    [Theory]
    [InlineData("GetRtEntitiesByType@1", "PipelineExecution/GetRtEntitiesByType@1")]
    [InlineData("GetQueryById@1", "PipelineExecution/ForEach@1/GetQueryById@1")]
    public void DryRun_NoTake_WarnsOncePerExecutionAndNode_NamesTheRead_CountsWouldRefuse(string node, string path)
    {
        using var execution = RuntimeReadScope.BeginExecution(
            new RuntimeReadExecution(Tenant, "pipeline-1", null, "flow-1", "exec-1"));
        using (RuntimeReadScope.BeginNode(node, path, "0:" + path))
        {
            for (var i = 0; i < 4; i++)
            {
                var decision = _policy.Apply(Tenant, CkType, node, path, null);
                Assert.Equal(RuntimeReadCapOutcome.Unchanged, decision.Outcome);
                Assert.Null(decision.Take);
            }
        }

        var warning = Assert.Single(_logger.Warnings);
        Assert.Equal(RuntimeReadCapEvents.WouldRefuseRead, warning.EventId);
        Assert.Equal(41005, warning.EventId.Id);
        Assert.Equal("RuntimeReadGuard.WouldRefuseRead", warning.EventId.Name);
        Assert.Equal(Tenant, warning.State["TenantId"]);
        Assert.Equal(node, warning.State["NodeType"]);
        Assert.Equal(path, warning.State["NodePath"]);
        Assert.Equal(CkType, warning.State["CkTypeId"]);
        Assert.Equal("null", warning.State["Take"]);
        Assert.Equal(1000, warning.State["EnforceLimit"]);
        Assert.Equal("pipeline-1", warning.State["PipelineId"]);
        Assert.Equal("exec-1", warning.State["ExecutionId"]);
        Assert.Equal(1, CollectCount(RuntimeReadCapPolicy.WouldRefuseModeLabel, node));
        Assert.Equal(0, CollectCount(RuntimeReadCapPolicy.CappedModeLabel, node));
        Assert.Equal(0, CollectCount(RuntimeReadCapPolicy.RefusedModeLabel, node));
    }

    [Theory]
    [InlineData(5001)]
    [InlineData(50000)]
    public void DryRun_DecidedSettings_TakeAboveMaxResultTake_IsCappedAndWouldBeRefused_BothReported(int take)
    {
        _options.DefaultTake = 1000;
        _options.MaxResultTake = 5000;
        using var execution = RuntimeReadScope.BeginExecution(
            new RuntimeReadExecution(Tenant, "pipeline-1", null, "flow-1", "exec-1"));
        using (RuntimeReadScope.BeginNode(Node, Path, "0:PipelineExecution/0:GetRtEntitiesByType@1"))
        {
            for (var i = 0; i < 3; i++)
            {
                var decision = _policy.Apply(Tenant, CkType, Node, Path, take);
                Assert.Equal(RuntimeReadCapOutcome.Capped, decision.Outcome);
                Assert.Equal(5000, decision.Take);
            }
        }

        Assert.Single(_logger.Warnings, w => w.EventId == RuntimeReadCapEvents.CappedRead);
        var dryRun = Assert.Single(_logger.Warnings, w => w.EventId == RuntimeReadCapEvents.WouldRefuseRead);
        Assert.Equal(take.ToString(System.Globalization.CultureInfo.InvariantCulture), dryRun.State["Take"]);
        Assert.Equal(5000, dryRun.State["EnforceLimit"]);
        Assert.Equal("5000", dryRun.State["EffectiveTake"]);
        Assert.Equal(1, CollectCount(RuntimeReadCapPolicy.CappedModeLabel));
        Assert.Equal(1, CollectCount(RuntimeReadCapPolicy.WouldRefuseModeLabel));
    }

    [Fact]
    public void DryRun_WithoutMaxResultTake_TakeAboveMaxTake_ReadUnchanged_Reported()
    {
        using var execution = RuntimeReadScope.BeginExecution(
            new RuntimeReadExecution(Tenant, "pipeline-1", null, "flow-1", "exec-1"));
        using (RuntimeReadScope.BeginNode(Node, Path, "0:PipelineExecution/0:GetRtEntitiesByType@1"))
        {
            var decision = _policy.Apply(Tenant, CkType, Node, Path, 1001);
            Assert.Equal(RuntimeReadCapOutcome.Unchanged, decision.Outcome);
            Assert.Equal(1001, decision.Take);
        }

        var warning = Assert.Single(_logger.Warnings);
        Assert.Equal(RuntimeReadCapEvents.WouldRefuseRead, warning.EventId);
        Assert.Equal("1001", warning.State["Take"]);
        Assert.Equal(1000, warning.State["EnforceLimit"]);
    }

    [Fact]
    public void DryRun_TwoNodesOfOneExecution_AreReportedEachOnce()
    {
        using var execution = RuntimeReadScope.BeginExecution(
            new RuntimeReadExecution(Tenant, "pipeline-1", null, "flow-1", "exec-1"));
        using (RuntimeReadScope.BeginNode(Node, Path, "0:PipelineExecution/0:GetRtEntitiesByType@1"))
        {
            _policy.Apply(Tenant, CkType, Node, Path, null);
            _policy.Apply(Tenant, CkType, Node, Path, null);
        }

        using (RuntimeReadScope.BeginNode(Node, Path + "/2", "0:PipelineExecution/1:GetRtEntitiesByType@1"))
        {
            _policy.Apply(Tenant, CkType, Node, Path + "/2", null);
        }

        Assert.Equal(2, _logger.Warnings.Count(w => w.EventId == RuntimeReadCapEvents.WouldRefuseRead));
        Assert.Equal(2, CollectCount(RuntimeReadCapPolicy.WouldRefuseModeLabel));
    }

    [Theory]
    [InlineData("Off", null)]
    [InlineData("Off", 50000)]
    [InlineData("Enforce", null)]
    [InlineData("Enforce", 50000)]
    public void DryRun_NoEventInOffOrEnforce(string mode, int? take)
    {
        _options.Mode = mode;
        _options.MaxResultTake = 5000;
        _policy.Apply(Tenant, CkType, Node, Path, take);

        Assert.DoesNotContain(_logger.Warnings, w => w.EventId == RuntimeReadCapEvents.WouldRefuseRead);
        Assert.Equal(0, CollectCount(RuntimeReadCapPolicy.WouldRefuseModeLabel));
    }

    [Theory]
    // take, defaultTake, maxResult
    [InlineData(null, 1000, 5000)]
    [InlineData(5000, 1000, 5000)]
    [InlineData(1000, null, null)]
    [InlineData(0, null, null)]
    public void DryRun_NoEvent_WhereEnforceWouldNotRefuse(int? take, int? defaultTake, int? maxResult)
    {
        _options.DefaultTake = defaultTake;
        _options.MaxResultTake = maxResult;
        _policy.Apply(Tenant, CkType, Node, Path, take);

        Assert.DoesNotContain(_logger.Warnings, w => w.EventId == RuntimeReadCapEvents.WouldRefuseRead);
        Assert.Equal(0, CollectCount(RuntimeReadCapPolicy.WouldRefuseModeLabel));
    }

    [Fact]
    public void DryRun_OutsideAnExecution_OncePerTenantCkTypeAndHour_OwnThrottle_ForgottenPerTenant()
    {
        var time = new ManualTimeProvider();
        var logger = new CapturingLogger();
        var options = new RuntimeReadGuardOptions { DefaultTake = 1000, MaxResultTake = 5000 };
        var guard = new RuntimeReadGuard(() => options, new RuntimeReadGuardMetrics(_meterFactory), logger, time);
        var policy = new RuntimeReadCapPolicy(guard);

        // Capped and would be refused: both reported once, neither throttle swallows the other.
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(5000, policy.Apply(Tenant, CkType, Node, Path, 50000).Take);
        }

        Assert.Single(logger.Warnings, w => w.EventId == RuntimeReadCapEvents.CappedRead);
        Assert.Single(logger.Warnings, w => w.EventId == RuntimeReadCapEvents.WouldRefuseRead);
        Assert.Equal(1, CollectCount(RuntimeReadCapPolicy.WouldRefuseModeLabel));

        // Another CK type and another tenant are reported on their own.
        policy.Apply(Tenant, "Test-1.0.0/Other", Node, Path, 50000);
        policy.Apply("tenant-b", CkType, Node, Path, 50000);
        Assert.Equal(3, logger.Warnings.Count(w => w.EventId == RuntimeReadCapEvents.WouldRefuseRead));

        // Within the hour nothing more, after it once again.
        time.Advance(TimeSpan.FromMinutes(59));
        policy.Apply(Tenant, CkType, Node, Path, 50000);
        Assert.Equal(3, logger.Warnings.Count(w => w.EventId == RuntimeReadCapEvents.WouldRefuseRead));
        time.Advance(TimeSpan.FromMinutes(1));
        policy.Apply(Tenant, CkType, Node, Path, 50000);
        Assert.Equal(4, logger.Warnings.Count(w => w.EventId == RuntimeReadCapEvents.WouldRefuseRead));
        Assert.Equal(2, CollectCount(RuntimeReadCapPolicy.WouldRefuseModeLabel));

        // The tenant's throttle is forgotten with the others.
        guard.ForgetTenant(Tenant);
        policy.Apply(Tenant, CkType, Node, Path, 50000);
        Assert.Equal(5, logger.Warnings.Count(w => w.EventId == RuntimeReadCapEvents.WouldRefuseRead));
    }

    private long CollectCount(string mode) => CollectCount(mode, Node);

    private long CollectCount(string mode, string nodeType)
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
                        Equals(m.Tags["node_type"], nodeType) && Equals(m.Tags["mode"], mode))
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

        public List<LogEntry> Errors
        {
            get
            {
                lock (_entries)
                {
                    return _entries.Where(e => e.Level == LogLevel.Error).ToList();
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

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }
}
