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
///     AB#8911, AB#11347, AB#11348: the limits of node reads - no take / take = limit / take = limit + 1 in each mode,
///     with and without DefaultTake, the abuse cases of the invariant (A1-A4, A6-A8; A5 paging is tested in the mesh
///     adapter), Warn never changing a read, the case of every read (once per execution and node in log and metric),
///     DefaultTake bounded by the effective maximum (with the startup report), an unbindable section failing closed in
///     Enforce, one options read per decision and the hourly throttles.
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
    // take, defaultTake, outcome in Enforce, limit
    [InlineData(null, null, RuntimeReadCapOutcome.Refused, 100)]
    [InlineData(null, 50, RuntimeReadCapOutcome.Limited, 50)]
    [InlineData(99, null, RuntimeReadCapOutcome.Unchanged, 100)]
    [InlineData(100, null, RuntimeReadCapOutcome.Unchanged, 100)]
    [InlineData(100, 50, RuntimeReadCapOutcome.Unchanged, 100)]
    [InlineData(101, null, RuntimeReadCapOutcome.Refused, 100)]
    [InlineData(101, 50, RuntimeReadCapOutcome.Refused, 100)]
    public void Matrix_WithMaxResultTake100_EnforceDecides_WarnOnlyJudges(int? take, int? defaultTake,
        RuntimeReadCapOutcome outcome, int limit)
    {
        var enforce = Decide(RuntimeReadGuardMode.Enforce, take, defaultTake, maxResult: 100);
        Assert.Equal(outcome, enforce.Outcome);
        Assert.Equal(limit, enforce.Limit);
        // Never a smaller take than the node asked for: a read is complete, fails or is refused.
        Assert.Equal(outcome == RuntimeReadCapOutcome.Refused ? null : take, enforce.Take);

        var warn = Decide(RuntimeReadGuardMode.Warn, take, defaultTake, maxResult: 100);
        Assert.Equal(RuntimeReadCapOutcome.Unchanged, warn.Outcome);
        Assert.Equal(take, warn.Take);
        Assert.Null(warn.Limit);
        Assert.Equal(outcome, warn.EnforceOutcome);
        Assert.Equal(limit, warn.EnforceLimit);
    }

    [Theory]
    [InlineData(49, false)]
    [InlineData(50, false)]
    [InlineData(51, true)]
    public void Limited_IsExceededOnlyAboveTheLimit_AndOnlyInEnforce(long hits, bool exceeded)
    {
        Assert.Equal(exceeded, Decide(RuntimeReadGuardMode.Enforce, null, 50).IsLimitExceeded(hits));
        Assert.False(Decide(RuntimeReadGuardMode.Warn, null, 50).IsLimitExceeded(hits));
        // A take of the author returns at most that many, however many match.
        Assert.False(Decide(RuntimeReadGuardMode.Enforce, 10, 50).IsLimitExceeded(hits));
    }

    [Theory]
    // defaultTake, maxResult, limit per origin
    [InlineData(null, null, 1000)]
    [InlineData(null, 5000, 5000)]
    [InlineData(50, null, 50)]
    [InlineData(50, 5000, 50)]
    [InlineData(5000, null, 1000)]
    public void PerOrigin_WithoutATakeOption_IsLimitedAndNeverRefused(int? defaultTake, int? maxResult, int limit)
    {
        var decision = RuntimeReadCapPolicy.Decide(
            new RuntimeReadCapSettings(RuntimeReadGuardMode.Enforce, 1000, defaultTake, maxResult), null, true);

        Assert.Equal(RuntimeReadCapOutcome.Limited, decision.Outcome);
        Assert.Equal(limit, decision.Limit);
        Assert.Equal(RuntimeReadCapOutcome.Unchanged, RuntimeReadCapPolicy.Decide(
            new RuntimeReadCapSettings(RuntimeReadGuardMode.Warn, 1000, defaultTake, maxResult), null, true).Outcome);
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
    public void A1_TakeAboveMaxResultTake_WarnKeepsItEnforceRefuses()
    {
        Assert.Equal(50000, Decide(RuntimeReadGuardMode.Warn, 50000, maxResult: 500).Take);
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
        Assert.Equal(RuntimeReadCapOutcome.Limited,
            Decide(RuntimeReadGuardMode.Enforce, -1, defaultTake: 10).Outcome);
        Assert.Equal(RuntimeReadCapOutcome.Refused, Decide(RuntimeReadGuardMode.Enforce, -5).Outcome);
    }

    [Fact]
    public void A3_IntMaxValue_CountsAsNoTake_NeverPassedThrough()
    {
        Assert.Equal(10, Decide(RuntimeReadGuardMode.Enforce, int.MaxValue, defaultTake: 10).Limit);
        Assert.Equal(RuntimeReadCapOutcome.Refused,
            Decide(RuntimeReadGuardMode.Enforce, int.MaxValue, maxResult: int.MaxValue).Outcome);
    }

    // Abuse case: a host that does not handle Limited runs the read with Take and no bound. A host that says so is
    // refused (HostThatDoesNotHandleLimited_*). The engine keeps the contract a host needs to fail closed: Limited is the only outcome of a read without take in
    // Enforce besides Refused, it always carries a Limit of at least 1 and the node's own (missing) take, and Capped is
    // never produced.
    [Theory]
    [InlineData(null, null, null, false)]
    [InlineData(null, null, null, true)]
    [InlineData(-1, 50, null, false)]
    [InlineData(int.MaxValue, 50, 100, false)]
    [InlineData(null, 50, null, false)]
    [InlineData(null, 5000, 100, false)]
    [InlineData(null, null, 100, true)]
    [InlineData(null, 50, 100, true)]
    public void Limited_AlwaysCarriesTheLimit_AndTheNodesOwnTake_CappedIsNeverProduced(int? take, int? defaultTake,
        int? maxResult, bool perOrigin)
    {
        foreach (var mode in Enum.GetValues<RuntimeReadGuardMode>())
        {
            var decision = RuntimeReadCapPolicy.Decide(
                new RuntimeReadCapSettings(mode, 1000, defaultTake, maxResult), take, perOrigin);

            Assert.NotEqual(RuntimeReadCapOutcome.Capped, decision.Outcome);
            Assert.NotEqual(RuntimeReadCapOutcome.Capped, decision.EnforceOutcome);
            if (decision.Outcome != RuntimeReadCapOutcome.Limited)
            {
                Assert.True(mode != RuntimeReadGuardMode.Enforce || decision.Outcome == RuntimeReadCapOutcome.Refused,
                    $"Enforce must limit or refuse a read without take, got {decision.Outcome}");
                continue;
            }

            Assert.Equal(RuntimeReadGuardMode.Enforce, mode);
            Assert.True(decision.Limit is >= 1, "Limited without a limit");
            Assert.Equal(take, decision.Take);
            Assert.True(RuntimeReadCapPolicy.IsNoTake(decision.Take));
            Assert.True(decision.IsLimitExceeded(decision.Limit!.Value + 1L));
            Assert.False(decision.IsLimitExceeded(decision.Limit.Value));
        }
    }

    [Theory]
    // take, defaultTake, maxResult, limit of the refusal (the largest take that runs)
    [InlineData(null, 50, null, 1000)]
    [InlineData(-1, 50, 100, 100)]
    [InlineData(int.MaxValue, 50, 100, 100)]
    [InlineData(null, 5000, 100, 100)]
    [InlineData(null, null, null, 1000)]
    public void HostThatDoesNotHandleLimited_ReadWithoutTake_IsRefusedInEnforce_AndUnchangedOtherwise(int? take,
        int? defaultTake, int? maxResult, int limit)
    {
        foreach (var mode in Enum.GetValues<RuntimeReadGuardMode>())
        {
            var decision = ApplyDeclared(mode, take, defaultTake, maxResult, handlesLimited: false);

            var enforced = mode == RuntimeReadGuardMode.Enforce;
            Assert.Equal(enforced ? RuntimeReadCapOutcome.Refused : RuntimeReadCapOutcome.Unchanged, decision.Outcome);
            Assert.Equal(enforced ? null : take, decision.Take);
            Assert.Equal(enforced ? limit : null, decision.Limit);
        }
    }

    [Theory]
    [InlineData(0, RuntimeReadCapOutcome.Unchanged)]
    [InlineData(100, RuntimeReadCapOutcome.Unchanged)]
    [InlineData(101, RuntimeReadCapOutcome.Refused)]
    public void ATakeOfTheAuthor_IsDecidedTheSame_WhateverTheHostDeclares(int take, RuntimeReadCapOutcome outcome)
    {
        Assert.Equal(outcome, ApplyDeclared(RuntimeReadGuardMode.Enforce, take, 50, 100, true).Outcome);
        Assert.Equal(outcome, ApplyDeclared(RuntimeReadGuardMode.Enforce, take, 50, 100, false).Outcome);
    }

    [Fact]
    public void ReadWithoutTake_IsLimited_ForAHostThatHandlesIt_AndStillWithoutADeclaration()
    {
        var declared = ApplyDeclared(RuntimeReadGuardMode.Enforce, null, 50, null, true);

        Assert.Equal(RuntimeReadCapOutcome.Limited, declared.Outcome);
        Assert.Equal(50, declared.Limit);
        Assert.Equal(declared, ApplyDeclared(RuntimeReadGuardMode.Enforce, null, 50, null, null));
    }

    /// <summary>One decision through the public API; <paramref name="handlesLimited" /> null: without a declaration.</summary>
    private RuntimeReadCapDecision ApplyDeclared(RuntimeReadGuardMode mode, int? take, int? defaultTake, int? maxResult,
        bool? handlesLimited)
    {
        var options = new RuntimeReadGuardOptions
        {
            Mode = mode.ToString(), DefaultTake = defaultTake, MaxResultTake = maxResult
        };
        var policy = RuntimeReadCapPolicy.Create(() => options,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, _meterFactory);
        return handlesLimited is { } declared
            ? policy.Apply("t", "Test/Type", "Node@1", "path", take, declared)
            : policy.Apply("t", "Test/Type", "Node@1", "path", take);
    }

    [Fact]
    public void A4_NullTake_IsLimitedToTheDefault()
    {
        var decision = Decide(RuntimeReadGuardMode.Enforce, null, defaultTake: 250);

        Assert.Equal(RuntimeReadCapOutcome.Limited, decision.Outcome);
        Assert.Equal(250, decision.Limit);
        Assert.Null(decision.Take);
    }

    [Fact]
    public void A6_DefaultAboveMaxResultTake_MaxResultTakeWins()
    {
        var decision = Decide(RuntimeReadGuardMode.Enforce, null, defaultTake: 5000, maxResult: 500);

        Assert.Equal(RuntimeReadCapOutcome.Limited, decision.Outcome);
        Assert.Equal(500, decision.Limit);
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
        Assert.Equal(2, CollectCase(RuntimeReadCases.Refused));
    }

    // ---- DefaultTake bounded by the effective maximum ----

    [Theory]
    // take, defaultTake, maxResult, outcome, limit
    [InlineData(null, 5000, null, RuntimeReadCapOutcome.Limited, 1000)]
    [InlineData(5000, 5000, null, RuntimeReadCapOutcome.Refused, 1000)]
    [InlineData(1000, 5000, null, RuntimeReadCapOutcome.Unchanged, 1000)]
    [InlineData(null, 50000, 5000, RuntimeReadCapOutcome.Limited, 5000)]
    [InlineData(null, 500, null, RuntimeReadCapOutcome.Limited, 500)]
    public void DefaultTake_IsBoundedByTheEffectiveMaximum_SameBoundAsAnExplicitTake(int? take, int defaultTake,
        int? maxResult, RuntimeReadCapOutcome outcome, int limit)
    {
        var decision = Decide(RuntimeReadGuardMode.Enforce, take, defaultTake, maxResult);

        Assert.Equal(outcome, decision.Outcome);
        Assert.Equal(limit, decision.Limit);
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
            Assert.Equal(1000, policy.Apply(Tenant, CkType, Node, Path, null).Limit);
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
        Assert.Equal(RuntimeReadCapOutcome.Limited, decision.Outcome);
        Assert.Equal(200, decision.Limit);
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

    // ---- The case of every read (AB#11348): once per execution and node, in the log and in the metric ----

    [Theory]
    // take, defaultTake, maxResult, hits, pages, case, event
    [InlineData(null, 50, 100, 50, 1, RuntimeReadCases.Ok, 41009)]
    [InlineData(null, 50, 100, 50, 3, RuntimeReadCases.Paged, 41009)]
    [InlineData(null, 50, 100, 51, 1, RuntimeReadCases.WouldFail, 41007)]
    [InlineData(null, 500, 100, 101, 1, RuntimeReadCases.WouldFail, 41007)]
    [InlineData(100, 50, 100, 5000, 1, RuntimeReadCases.Ok, 41009)]
    [InlineData(101, 50, 100, 3, 1, RuntimeReadCases.WouldRefuse, 41005)]
    [InlineData(0, 50, 100, 5000, 1, RuntimeReadCases.Ok, 41009)]
    // One cap set: the other one is judged as Enforce judges it.
    [InlineData(null, null, 100, 3, 1, RuntimeReadCases.WouldRefuse, 41005)]
    [InlineData(1001, 50, null, 3, 1, RuntimeReadCases.WouldRefuse, 41005)]
    [InlineData(null, 5000, null, 1001, 2, RuntimeReadCases.WouldFail, 41007)]
    // No planned limits: never "would be refused".
    [InlineData(null, null, null, 3, 1, RuntimeReadCases.NotConfigured, 41008)]
    [InlineData(-1, null, null, 3, 1, RuntimeReadCases.NotConfigured, 41008)]
    [InlineData(int.MaxValue, null, null, 5000, 5, RuntimeReadCases.NotConfigured, 41008)]
    [InlineData(1001, null, null, 5000, 2, RuntimeReadCases.NotConfigured, 41008)]
    [InlineData(1000, null, null, 5000, 1, RuntimeReadCases.Ok, 41009)]
    public void Warn_ReportsTheCaseOnce_NamesNodeAndPipeline_AndNeverChangesTheRead(int? take, int? defaultTake,
        int? maxResult, long hits, int pages, string expected, int eventId)
    {
        _options.DefaultTake = defaultTake;
        _options.MaxResultTake = maxResult;

        InExecution(() =>
        {
            for (var i = 0; i < 4; i++)
            {
                var decision = _policy.Apply(Tenant, CkType, Node, Path, take);
                Assert.Equal(RuntimeReadCapOutcome.Unchanged, decision.Outcome);
                Assert.Equal(take, decision.Take);
                _policy.Report(decision, Tenant, CkType, Node, Path, hits, pages);
            }
        });

        var entry = Assert.Single(CaseEvents(_logger));
        Assert.Equal(eventId, entry.EventId.Id);
        Assert.Equal(eventId is 41005 or 41007 ? LogLevel.Warning : LogLevel.Information, entry.Level);
        Assert.Equal(expected, entry.State["Case"]);
        Assert.Equal(Tenant, entry.State["TenantId"]);
        Assert.Equal(CkType, entry.State["CkTypeId"]);
        Assert.Equal(Node, entry.State["NodeType"]);
        Assert.Equal(Path, entry.State["NodePath"]);
        Assert.Equal("pipeline-1", entry.State["PipelineId"]);
        Assert.Equal("exec-1", entry.State["ExecutionId"]);
        Assert.Equal(hits, entry.State["Hits"]);
        Assert.Equal(1, CollectCase(expected));
        Assert.Equal(1, CollectCase(null));
        Assert.Equal(expected == RuntimeReadCases.WouldRefuse ? 1 : 0,
            CollectCount(RuntimeReadCapPolicy.WouldRefuseModeLabel));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(101)]
    [InlineData(1001)]
    [InlineData(int.MaxValue)]
    public void Warn_JudgesExactlyWhatEnforceDoes(int? take)
    {
        foreach (var defaultTake in new int?[] { null, 50, 5000 })
        foreach (var maxResult in new int?[] { null, 100 })
        foreach (var hits in new long[] { 0, 50, 51, 100, 101, 1000, 1001 })
        {
            if (defaultTake is null && maxResult is null)
            {
                continue;
            }

            var warn = Decide(RuntimeReadGuardMode.Warn, take, defaultTake, maxResult).Judge(hits, 1);
            var enforce = Decide(RuntimeReadGuardMode.Enforce, take, defaultTake, maxResult).Judge(hits, 1);

            Assert.Equal(enforce switch
            {
                RuntimeReadCases.Failed => RuntimeReadCases.WouldFail,
                RuntimeReadCases.Refused => RuntimeReadCases.WouldRefuse,
                _ => enforce
            }, warn);
        }
    }

    [Theory]
    [InlineData(50, RuntimeReadCases.Ok)]
    [InlineData(51, RuntimeReadCases.Failed)]
    public void Enforce_Event41003_OnlyWhenTheLimitIsExceeded_EveryTime(long hits, string expected)
    {
        _options.Mode = "Enforce";
        _options.DefaultTake = 50;

        InExecution(() =>
        {
            for (var i = 0; i < 2; i++)
            {
                _policy.Report(_policy.Apply(Tenant, CkType, Node, Path, null), Tenant, CkType, Node, Path, hits, 1,
                    "origin-1");
            }
        });

        var failures = _logger.Warnings.Where(w => w.EventId.Id == 41003).ToList();
        Assert.Equal(expected == RuntimeReadCases.Failed ? 2 : 0, failures.Count);
        Assert.Equal(expected == RuntimeReadCases.Failed ? 2 : 1, CollectCase(expected));
        Assert.All(failures, f =>
        {
            Assert.Equal(50, f.State["Limit"]);
            Assert.Equal(hits, f.State["Hits"]);
            Assert.Equal("origin-1", f.State["OriginRtId"]);
            Assert.Equal("pipeline-1", f.State["PipelineId"]);
        });
        Assert.DoesNotContain(_logger.Warnings, w => w.EventId.Id is 41004 or 41005 or 41007);
    }

    [Fact]
    public void Enforce_ARefusedRead_IsReportedByApplyOnly()
    {
        _options.Mode = "Enforce";

        InExecution(() =>
            _policy.Report(_policy.Apply(Tenant, CkType, Node, Path, null), Tenant, CkType, Node, Path, 0, 0));

        Assert.Equal(41004, Assert.Single(_logger.Warnings).EventId.Id);
        Assert.Equal(1, CollectCase(null));
    }

    [Fact]
    public void Off_ReportsNothing()
    {
        _options.Mode = "Off";
        _options.DefaultTake = 1;

        InExecution(() =>
            _policy.Report(_policy.Apply(Tenant, CkType, Node, Path, null), Tenant, CkType, Node, Path, 5000, 5));

        Assert.Empty(CaseEvents(_logger));
        Assert.Equal(0, CollectCase(null));
    }

    [Fact]
    public void OneNode_TwoTenantsAndTwoCases_AreReportedEachOnce()
    {
        _options.DefaultTake = 50;

        InExecution(() =>
        {
            var decision = _policy.Apply(Tenant, CkType, Node, Path, null);
            for (var i = 0; i < 2; i++)
            {
                _policy.Report(decision, Tenant, CkType, Node, Path, 10, 1);
                _policy.Report(decision, Tenant, CkType, Node, Path, 51, 1);
                _policy.Report(decision, "tenant-b", CkType, Node, Path, 60, 1);
            }
        });

        Assert.Equal([Tenant, "tenant-b"], _logger.Warnings.Where(w => w.EventId.Id == 41007)
            .Select(w => w.State["TenantId"]));
        Assert.Equal(1, CollectCase(RuntimeReadCases.Ok));
        Assert.Equal(1, CollectCase(RuntimeReadCases.WouldFail));
    }

    [Fact]
    public void WithinLimits_IsLoggedOncePerPipelineNodeAndHour_ButCountedPerExecution()
    {
        var time = new ManualTimeProvider();
        var logger = new CapturingLogger();
        var options = new RuntimeReadGuardOptions { DefaultTake = 50 };
        var guard = new RuntimeReadGuard(() => options, new RuntimeReadGuardMetrics(_meterFactory), logger, time);
        var policy = new RuntimeReadCapPolicy(guard);

        void Run(string pipeline) => InExecution(() =>
            policy.Report(policy.Apply(Tenant, CkType, Node, Path, null), Tenant, CkType, Node, Path, 5, 1), pipeline);

        Run("pipeline-1");
        Run("pipeline-1");
        Run("pipeline-2");
        Assert.Equal(["pipeline-1", "pipeline-2"], CaseEvents(logger).Select(e => e.State["PipelineId"]));
        Assert.Equal(3, CollectCase(RuntimeReadCases.Ok));

        time.Advance(TimeSpan.FromHours(1));
        Run("pipeline-1");
        Assert.Equal(3, CaseEvents(logger).Count);

        guard.ForgetTenant(Tenant);
        Run("pipeline-1");
        Assert.Equal(4, CaseEvents(logger).Count);
    }

    [Theory]
    [InlineData(50, 41009)]
    [InlineData(null, 41008)]
    public void InformationEvents_AreBoundedPerProcessAndHour_WhateverTheNumberOfPipelines(int? defaultTake, int eventId)
    {
        const int max = RuntimeReadGuard.MaxNodeReadInformationPerHour;
        var time = new ManualTimeProvider();
        var logger = new CapturingLogger();
        var options = new RuntimeReadGuardOptions { DefaultTake = defaultTake };
        var guard = new RuntimeReadGuard(() => options, new RuntimeReadGuardMetrics(_meterFactory), logger, time);
        var policy = new RuntimeReadCapPolicy(guard);

        void Run(string pipeline) => InExecution(() =>
            policy.Report(policy.Apply(Tenant, CkType, Node, Path, null), Tenant, CkType, Node, Path, 5, 1), pipeline);

        void RunAll()
        {
            for (var i = 0; i < max + 200; i++)
            {
                Run($"pipeline-{i}");
            }
        }

        int Count(int id) => logger.All.Count(e => e.EventId.Id == id);

        RunAll();
        RunAll();
        guard.ForgetTenant(Tenant); // must not refill the budget
        RunAll();
        Assert.Equal(max, Count(eventId));
        Assert.Equal(1, Count(41010));

        // The used-up budget never leaves out a warning.
        options.DefaultTake = 2;
        Run("pipeline-above");
        Assert.Equal(1, Count(41007));
        options.DefaultTake = defaultTake;

        time.Advance(TimeSpan.FromHours(1));
        RunAll();
        Assert.Equal(2 * max, Count(eventId));
        Assert.Equal(2, Count(41010));
    }

    // Abuse case (Tyr, #345, (c)): one tenant uses up the information budget the process shares (5000 lines of 41008
    // and 41009 per hour). The other tenant's 41009 lines are then left out of the log, which the budget allows and
    // the docs say (a missing 41009 after a 41010 proves nothing). Its evidence is never left out: its reads are counted
    // in its own node_reads series, its warnings are logged, and 41010 says once that the log is incomplete.
    [Fact]
    public void OneTenantUsingUpTheInformationBudget_NeverHidesAnotherTenantsCountOrWarnings_And41010SaysSo()
    {
        const int max = RuntimeReadGuard.MaxNodeReadInformationPerHour;
        const string other = "tenant-b";
        var time = new ManualTimeProvider();
        var logger = new CapturingLogger();
        var options = new RuntimeReadGuardOptions { DefaultTake = 50 };
        var guard = new RuntimeReadGuard(() => options, new RuntimeReadGuardMetrics(_meterFactory), logger, time);
        var policy = new RuntimeReadCapPolicy(guard);

        void Run(string tenant, string pipeline, long hits) => InExecution(() =>
                policy.Report(policy.Apply(tenant, CkType, Node, Path, null), tenant, CkType, Node, Path, hits, 1),
            pipeline, tenant);

        List<LogEntry> Events(int id, string tenant) =>
            logger.All.Where(e => e.EventId.Id == id && Equals(e.State["TenantId"], tenant)).ToList();

        for (var i = 0; i < max; i++)
        {
            Run(Tenant, $"pipeline-{i}", 5);
        }

        Assert.Equal(max, Events(41009, Tenant).Count);
        Assert.DoesNotContain(logger.All, e => e.EventId.Id == 41010);

        Run(other, "pipeline-b1", 5);
        Run(other, "pipeline-b2", 5);
        Assert.Empty(Events(41009, other));
        Assert.Single(logger.All, e => e.EventId.Id == 41010);
        Assert.Equal(2, CollectCase(RuntimeReadCases.Ok, other));

        Run(other, "pipeline-b3", 51);
        var warning = Assert.Single(Events(41007, other));
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Equal(1, CollectCase(RuntimeReadCases.WouldFail, other));
        Assert.Single(logger.All, e => e.EventId.Id == 41010);

        // The next hour the other tenant's 41009 is logged again.
        time.Advance(TimeSpan.FromHours(1));
        Run(other, "pipeline-b1", 5);
        Assert.Single(Events(41009, other));
    }

    [Theory]
    [InlineData(50, 41009)]
    [InlineData(null, 41008)]
    public void InformationEvents_OfANodeInALoop_AreLoggedOnce_NotPerIterationOrExecution(int? defaultTake, int eventId)
    {
        _options.DefaultTake = defaultTake;

        for (var execution = 0; execution < 3; execution++)
        {
            using var scope = RuntimeReadScope.BeginExecution(
                new RuntimeReadExecution(Tenant, "pipeline-1", null, "flow-1", $"exec-{execution}"));
            for (var i = 0; i < 20; i++)
            {
                var path = $"ForEach@1/[{i}]/{Node}";
                using (RuntimeReadScope.BeginNode(Node, path, $"0:ForEach@1/0:{Node}"))
                {
                    _policy.Report(_policy.Apply(Tenant, CkType, Node, path, null), Tenant, CkType, Node, path, 5, 1);
                }
            }
        }

        Assert.Equal(eventId, Assert.Single(CaseEvents(_logger)).EventId.Id);
    }

    [Fact]
    public void Events_CarryOnlyIdentifiersLimitsAndCounts()
    {
        string[] allowed =
        [
            "NodeType", "NodePath", "CkTypeId", "TenantId", "PipelineId", "ExecutionId", "OriginRtId", "Case", "Take",
            "Hits", "Limit", "EnforceLimit", "Pages", "Mode", "{OriginalFormat}"
        ];

        foreach (var (mode, defaultTake, take) in new (string, int?, int?)[]
                 {
                     ("Warn", 50, null), ("Warn", 2, null), ("Warn", 2, 5000), ("Warn", null, null),
                     ("Enforce", 50, null), ("Enforce", 2, null), ("Enforce", 2, 5000)
                 })
        {
            _options.Mode = mode;
            _options.DefaultTake = defaultTake;
            InExecution(() => _policy.Report(_policy.Apply(Tenant, CkType, Node, Path, take), Tenant, CkType, Node, Path,
                5, 1));
        }

        var events = _logger.All.Where(e => e.EventId.Id != 41002).ToList();
        Assert.Equal([41003, 41004, 41005, 41007, 41008, 41009], events.Select(e => e.EventId.Id).Distinct().Order());
        Assert.All(events, e => Assert.Empty(e.State.Keys.Except(allowed)));
    }

    [Fact]
    public void OutsideAnExecution_OncePerTenantCkTypeCaseAndHour_OwnThrottle_ForgottenPerTenant()
    {
        var time = new ManualTimeProvider();
        var logger = new CapturingLogger();
        var options = new RuntimeReadGuardOptions { DefaultTake = 20 };
        var guard = new RuntimeReadGuard(() => options, new RuntimeReadGuardMetrics(_meterFactory), logger, time);
        var policy = new RuntimeReadCapPolicy(guard);

        void Read(string tenant, string ckType) =>
            policy.Report(policy.Apply(tenant, ckType, Node, Path, null), tenant, ckType, Node, Path, 21, 1);

        int Reported() => logger.Warnings.Count(w => w.EventId == RuntimeReadCapEvents.WouldFailRead);

        // The guard's own unknown-caller report of the same tenant and CK type does not swallow this one.
        guard.Observe(Tenant, "ByType", CkType, null, null, 5000);
        for (var i = 0; i < 5; i++)
        {
            Read(Tenant, CkType);
        }

        Assert.Equal(1, Reported());
        Assert.Equal(1, CollectCase(RuntimeReadCases.WouldFail));

        Read(Tenant, "Test-1.0.0/Other");
        Read("tenant-b", CkType);
        Assert.Equal(3, Reported());

        time.Advance(TimeSpan.FromMinutes(59));
        Read(Tenant, CkType);
        Assert.Equal(3, Reported());
        time.Advance(TimeSpan.FromMinutes(1));
        Read(Tenant, CkType);
        Assert.Equal(4, Reported());

        guard.ForgetTenant(Tenant);
        Read(Tenant, CkType);
        Assert.Equal(5, Reported());
    }

    [Fact]
    public void Report_NeverThrows_WhenTheLoggerFails()
    {
        _options.DefaultTake = 5;
        var logger = A.Fake<ILogger>();
        A.CallTo(logger).Throws(() => new InvalidOperationException("logger down"));
        var policy = RuntimeReadCapPolicy.Create(() => _options, logger, _meterFactory);

        policy.Report(policy.Apply(Tenant, CkType, Node, Path, null), Tenant, CkType, Node, Path, 6, 1);
    }

    private static void InExecution(Action action, string pipeline = "pipeline-1", string tenant = Tenant)
    {
        using var execution = RuntimeReadScope.BeginExecution(
            new RuntimeReadExecution(tenant, pipeline, null, "flow-1", "exec-1"));
        using (RuntimeReadScope.BeginNode(Node, Path, "0:PipelineExecution/0:GetRtEntitiesByType@1"))
        {
            action();
        }
    }

    private static List<LogEntry> CaseEvents(CapturingLogger logger) =>
        logger.All.Where(e => e.State.ContainsKey("Case")).ToList();

    /// <summary>The count of one case (null: all cases) of the tenant, CK type and node of the tests.</summary>
    private long CollectCase(string? readCase, string tenant = Tenant) =>
        Collect(RuntimeReadGuardMetrics.NodeReadsMetricName, Node, "case", readCase, tenant);

    private long CollectCount(string mode) =>
        Collect(RuntimeReadGuardMetrics.UnboundedMetricName, Node, "mode", mode);

    private long Collect(string metric, string nodeType, string label, string? kind, string tenant = Tenant)
    {
        // The counter is observable: the first collection publishes new series as 0, the second the real value.
        var collections = new List<List<(long Value, Dictionary<string, object?> Tags)>>();
        List<(long, Dictionary<string, object?>)>? current = null;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == metric && _meterFactory.Owns(instrument.Meter))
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
            .Where(m => Equals(m.Tags["tenant"], tenant) && Equals(m.Tags["ck_type"], CkType) &&
                        Equals(m.Tags["node_type"], nodeType) && (kind is null || Equals(m.Tags[label], kind)))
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

        public List<LogEntry> All
        {
            get
            {
                lock (_entries)
                {
                    return _entries.ToList();
                }
            }
        }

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
