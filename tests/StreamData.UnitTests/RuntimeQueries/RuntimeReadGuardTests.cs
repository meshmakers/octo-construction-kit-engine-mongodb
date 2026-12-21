using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.UnitTests.RuntimeQueries;

/// <summary>
///     The runtime read guard: what counts as unbounded, one warning and one count per execution and node, reads
///     without execution rate-limited, suppressed reads and mode Off silent, and a counter whose first hit is
///     countable (exported as 0 first).
/// </summary>
public sealed class RuntimeReadGuardTests : IDisposable
{
    private const string Tenant = "tenant-a";
    private const string CkType = "Test-1.0.0/Meter";

    private readonly CapturingLogger _logger = new();
    private readonly TestMeterFactory _meterFactory = new();
    private readonly ManualTimeProvider _time = new();
    private readonly RuntimeReadGuardOptions _options = new();
    private readonly RuntimeReadGuard _guard;

    public RuntimeReadGuardTests()
    {
        _guard = new RuntimeReadGuard(() => _options, new RuntimeReadGuardMetrics(_meterFactory), _logger, _time);
    }

    public void Dispose() => _meterFactory.Dispose();

    [Theory]
    [InlineData(null, null, true)]
    [InlineData(int.MaxValue, null, true)]
    [InlineData(1001, null, true)]
    [InlineData(1000, null, false)]
    [InlineData(0, null, false)]
    [InlineData(null, 1000, false)]
    [InlineData(null, 1001, true)]
    [InlineData(int.MaxValue, 5, false)]
    [InlineData(-1, null, true)]
    public void IsUnbounded_TakeAboveLimitOrMissing_UnlessKeysBoundIt(int? take, int? keyCount, bool expected)
    {
        Assert.Equal(expected, RuntimeReadGuard.IsUnbounded(take, keyCount, 1000));
    }

    [Fact]
    public void IsUnbounded_TakeIntMaxValue_StaysUnbounded_EvenWithMaxTakeIntMaxValue()
    {
        // AC1: int.MaxValue is "take on paper only"; raising MaxTake to int.MaxValue must not hide such a read.
        Assert.True(RuntimeReadGuard.IsUnbounded(int.MaxValue, null, int.MaxValue));
        Assert.False(RuntimeReadGuard.IsUnbounded(int.MaxValue - 1, null, int.MaxValue));
    }

    [Fact]
    public void Observe_InsideNode_WarnsOncePerExecutionAndNode_AndCountsOnce()
    {
        using var execution = RuntimeReadScope.BeginExecution(
            new RuntimeReadExecution(Tenant, "pipeline-1", null, "flow-1", "exec-1"));
        using (RuntimeReadScope.BeginNode("GetRtEntitiesByType@1", "PipelineExecution/ForEach@1/GetRtEntitiesByType@1",
                   "0:PipelineExecution/1:ForEach@1/0:GetRtEntitiesByType@1"))
        {
            for (var i = 0; i < 5; i++)
            {
                _guard.Observe(Tenant, "ByType", CkType, null, null, 1234);
            }
        }

        var warning = Assert.Single(_logger.Warnings);
        Assert.Equal(RuntimeReadGuardEvents.UnboundedRead, warning.EventId);
        Assert.Equal("GetRtEntitiesByType@1", warning.State["NodeType"]);
        Assert.Equal("PipelineExecution/ForEach@1/GetRtEntitiesByType@1", warning.State["NodePath"]);
        Assert.Equal("pipeline-1", warning.State["PipelineId"]);
        Assert.Equal("flow-1", warning.State["DataFlowId"]);
        Assert.Equal("exec-1", warning.State["ExecutionId"]);
        Assert.Equal(CkType, warning.State["CkTypeId"]);
        Assert.Equal(Tenant, warning.State["TenantId"]);
        Assert.Equal("null", warning.State["Take"]);
        Assert.Equal(1234L, warning.State["ReturnedCount"]);
        // No pipeline name known: neither a property nor a placeholder.
        Assert.False(warning.State.ContainsKey("PipelineName"));

        Assert.Equal(1, CollectCount(Tenant, CkType, "GetRtEntitiesByType@1"));
    }

    [Fact]
    public void Observe_WithPipelineName_LogsTheName()
    {
        using var execution = RuntimeReadScope.BeginExecution(
            new RuntimeReadExecution(Tenant, "pipeline-1", "Import meters", "flow-1", "exec-1"));
        using (RuntimeReadScope.BeginNode("GetRtEntitiesByType@1", "PipelineExecution/GetRtEntitiesByType@1"))
        {
            _guard.Observe(Tenant, "ByType", CkType, null, null, 7);
        }

        var warning = Assert.Single(_logger.Warnings);
        Assert.Equal("Import meters", warning.State["PipelineName"]);
        Assert.Equal("pipeline-1", warning.State["PipelineId"]);
        Assert.Equal("flow-1", warning.State["DataFlowId"]);
    }

    [Fact]
    public void Observe_TwoNodesAndTwoExecutions_EachReportedOnce()
    {
        foreach (var executionId in new[] { "exec-1", "exec-2" })
        {
            using var execution = RuntimeReadScope.BeginExecution(
                new RuntimeReadExecution(Tenant, "pipeline-1", null, "flow-1", executionId));
            foreach (var key in new[] { "0:A", "1:A" })
            {
                using var node = RuntimeReadScope.BeginNode("A@1", "PipelineExecution/A@1", key);
                _guard.Observe(Tenant, "ByType", CkType, int.MaxValue, null, 3);
                _guard.Observe(Tenant, "ByType", CkType, int.MaxValue, null, 3);
            }
        }

        Assert.Equal(4, _logger.Warnings.Count);
        Assert.All(_logger.Warnings, w => Assert.Equal("int.MaxValue", w.State["Take"]));
        Assert.Equal(4, CollectCount(Tenant, CkType, "A@1"));
    }

    [Fact]
    public void Observe_BoundedRead_LogsAndCountsNothing()
    {
        using var execution = RuntimeReadScope.BeginExecution(new RuntimeReadExecution(Tenant, "p", null, "f", "e"));
        using var node = RuntimeReadScope.BeginNode("A@1", "A@1");

        _guard.Observe(Tenant, "ByType", CkType, 1000, null, 1000);
        _guard.Observe(Tenant, "ById", CkType, null, 20, 20);

        Assert.Empty(_logger.Warnings);
        Assert.Equal(0, CollectCount(Tenant, CkType, "A@1"));
    }

    [Fact]
    public void Observe_ModeOff_LogsAndCountsNothing()
    {
        _options.Mode = "off";
        using var execution = RuntimeReadScope.BeginExecution(new RuntimeReadExecution(Tenant, "p", null, "f", "e"));
        using var node = RuntimeReadScope.BeginNode("A@1", "A@1");

        _guard.Observe(Tenant, "ByType", CkType, null, null, 5);

        Assert.Empty(_logger.Warnings);
        Assert.Equal(0, CollectCount(Tenant, CkType, "A@1"));
    }

    [Fact]
    public void Defaults_AreWarnAnd1000_WithoutCaps()
    {
        // AB#9824 is visibility only: the default warns. AB#8911 adds Enforce and the caps, all off by default.
        var options = new RuntimeReadGuardOptions();
        Assert.Equal("Warn", options.Mode);
        Assert.True(options.TryGetMode(out var mode));
        Assert.Equal(RuntimeReadGuardMode.Warn, mode);
        Assert.Equal(1000, options.MaxTake);
        Assert.Equal(1000, RuntimeReadGuardOptions.DefaultMaxTake);
        Assert.Equal(["Off", "Warn", "Enforce"], Enum.GetNames<RuntimeReadGuardMode>());
        Assert.Null(options.DefaultTake);
        Assert.Null(options.MaxResultTake);
    }

    [Fact]
    public void Enforce_ObservedReads_AreReportedAsInWarn_NeverRefused()
    {
        // AB#8911: the guard's own reads (internal reads of the host) stay warn-only in Enforce.
        _options.Mode = "Enforce";
        using var execution = RuntimeReadScope.BeginExecution(new RuntimeReadExecution(Tenant, "p", null, "f", "e"));
        using (RuntimeReadScope.BeginNode("A@1", "A@1", "0:A@1"))
        {
            _guard.Observe(Tenant, "ByType", CkType, null, null, 5);
        }

        Assert.Equal(RuntimeReadGuardEvents.UnboundedRead, Assert.Single(_logger.Warnings).EventId);
        Assert.Equal(1, CollectCount(Tenant, CkType, "A@1"));
    }

    [Theory]
    [InlineData("Enforce,Off")]
    [InlineData("Refuse")]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("Off,Warn")]
    public void InvalidMode_IsLoggedOnce_AndTheGuardRunsAsWarn(string invalid)
    {
        _options.Mode = invalid;
        var guard = new RuntimeReadGuard(() => _options, new RuntimeReadGuardMetrics(_meterFactory), _logger, _time);
        using var execution = RuntimeReadScope.BeginExecution(new RuntimeReadExecution(Tenant, "p", null, "f", "e"));
        using (RuntimeReadScope.BeginNode("A@1", "A@1", "0:A@1"))
        {
            guard.Observe(Tenant, "ByType", CkType, null, null, 5);
        }

        using (RuntimeReadScope.BeginNode("B@1", "B@1", "1:B@1"))
        {
            guard.Observe(Tenant, "ByType", CkType, null, null, 5);
        }

        var configWarning = Assert.Single(_logger.Warnings,
            w => w.EventId == RuntimeReadGuardEvents.InvalidConfiguration);
        Assert.Equal(invalid, configWarning.State["InvalidMode"]);
        Assert.Equal("Off | Warn | Enforce", configWarning.State["ValidModes"]);
        Assert.Equal(2, _logger.Warnings.Count(w => w.EventId == RuntimeReadGuardEvents.UnboundedRead));
        Assert.True(guard.IsCandidate(null, null));
    }

    [Fact]
    public void UnbindableConfiguration_IsLoggedOnce_AndTheGuardRunsAsWarnWithTheDefaultLimit()
    {
        var guard = new RuntimeReadGuard(() => throw new InvalidOperationException("MaxTake 'abc' is no integer"),
            new RuntimeReadGuardMetrics(_meterFactory), _logger, _time);
        using var execution = RuntimeReadScope.BeginExecution(new RuntimeReadExecution(Tenant, "p", null, "f", "e"));
        using var node = RuntimeReadScope.BeginNode("A@1", "A@1");

        guard.Observe(Tenant, "ByType", CkType, 1000, null, 1000);
        guard.Observe(Tenant, "ByType", CkType, 1001, null, 1001);

        Assert.Single(_logger.Warnings, w => w.EventId == RuntimeReadGuardEvents.InvalidConfiguration);
        Assert.Equal(1000, Assert.Single(_logger.Warnings,
            w => w.EventId == RuntimeReadGuardEvents.UnboundedRead).State["MaxTake"]);
    }

    [Theory]
    [InlineData("Off", null, 1000, false, false)]
    [InlineData("Warn", null, 1000, false, true)]
    [InlineData("Enforce", null, 1000, true, true)]
    [InlineData("Enforce", 50, 1000, true, true)]
    [InlineData("Enforce", 50, 0, true, true)]
    [InlineData("Enforce", 50, 7, true, true)]
    public void AggregationLimits_FollowTheModeMaxResultTakeAndMaxGroups(string mode, int? maxResultTake,
        int maxGroups, bool enforce, bool bounded)
    {
        // AB#8917: entities bounded by MaxResultTake (AB#11308: unset 10000, in every mode but Off), groups by MaxGroups (below 1: default 1000).
        _options.Mode = mode;
        _options.MaxResultTake = maxResultTake;
        _options.MaxGroups = maxGroups;

        var limits = _guard.ResolveAggregationLimits(Tenant);

        if (!bounded)
        {
            Assert.Null(limits);
            return;
        }

        Assert.NotNull(limits);
        Assert.Equal(maxResultTake ?? 10_000, limits.MaxEntities);
        Assert.Equal(maxGroups > 0 ? maxGroups : RuntimeReadGuardOptions.DefaultMaxGroups, limits.MaxGroups);
        Assert.Equal(enforce, limits.Enforce);
    }

    [Fact]
    public void AggregationAboveLimit_IsLoggedWithEvent41006()
    {
        _options.Mode = "Warn";
        var limits = _guard.ResolveAggregationLimits(Tenant)!;

        using (RuntimeReadScope.BeginExecution(new RuntimeReadExecution(Tenant, "pipeline-1", null, null, "exec-1")))
        using (RuntimeReadScope.BeginNode("GetQueryById@1", "Pipeline/GetQueryById@1", "0:GetQueryById@1"))
        {
            limits.OnExceeded!(new RuntimeAggregationLimitExceeded(CkType, RuntimeAggregationLimitKind.Groups, 1000,
                1001, false));
        }

        var warning = Assert.Single(_logger.Warnings, w => w.EventId == RuntimeReadGuardEvents.AggregationAboveLimit);
        Assert.Equal(41006, warning.EventId.Id);
        Assert.Equal(CkType, warning.State["CkTypeId"]);
        Assert.Equal(Tenant, warning.State["TenantId"]);
        Assert.Equal("GetQueryById@1", warning.State["NodeType"]);
        Assert.Equal("pipeline-1", warning.State["PipelineId"]);
    }

    [Theory]
    [InlineData("Off", RuntimeReadGuardMode.Off)]
    [InlineData(" warn ", RuntimeReadGuardMode.Warn)]
    [InlineData("OFF", RuntimeReadGuardMode.Off)]
    public void ValidMode_IsParsedCaseInsensitive_WithoutConfigurationWarning(string text,
        RuntimeReadGuardMode expected)
    {
        _options.Mode = text;
        var guard = new RuntimeReadGuard(() => _options, new RuntimeReadGuardMetrics(_meterFactory), _logger, _time);

        Assert.Equal(expected, guard.ResolveSettings().Mode);
        Assert.DoesNotContain(_logger.Warnings, w => w.EventId == RuntimeReadGuardEvents.InvalidConfiguration);
    }

    [Fact]
    public void Observe_MaxTakeFromOptions_IsTheThreshold()
    {
        _options.MaxTake = 10;
        using var execution = RuntimeReadScope.BeginExecution(new RuntimeReadExecution(Tenant, "p", null, "f", "e"));
        using var node = RuntimeReadScope.BeginNode("A@1", "A@1");

        _guard.Observe(Tenant, "ByType", CkType, 10, null, 10);
        Assert.Empty(_logger.Warnings);

        _guard.Observe(Tenant, "ByType", CkType, 11, null, 11);
        Assert.Equal(10, Assert.Single(_logger.Warnings).State["MaxTake"]);
    }

    [Fact]
    public void Observe_Suppressed_LogsNothing()
    {
        using var execution = RuntimeReadScope.BeginExecution(new RuntimeReadExecution(Tenant, "p", null, "f", "e"));
        using var node = RuntimeReadScope.BeginNode("A@1", "A@1");
        using var suppressed = RuntimeReadScope.Suppress();

        _guard.Observe(Tenant, "ByType", CkType, null, null, 5);

        Assert.Empty(_logger.Warnings);
    }

    [Fact]
    public void Observe_SuppressedInternalReadInsideNode_DoesNotHideTheNodesOwnRead()
    {
        // The engine's data-policy table load runs suppressed inside the node (DataPermissionResolver); the node's
        // own unbounded read afterwards is the one reported, with its own CK type.
        using var execution = RuntimeReadScope.BeginExecution(new RuntimeReadExecution(Tenant, "p", null, "f", "e"));
        using var node = RuntimeReadScope.BeginNode("GetRtEntitiesByType@1", "PipelineExecution/GetRtEntitiesByType@1");
        using (RuntimeReadScope.Suppress())
        {
            _guard.Observe(Tenant, "ByType", "System.Identity/DataPolicy", null, null, 3);
        }

        _guard.Observe(Tenant, "ByType", CkType, null, null, 5);

        var warning = Assert.Single(_logger.Warnings);
        Assert.Equal(CkType, warning.State["CkTypeId"]);
        Assert.Equal("GetRtEntitiesByType@1", warning.State["NodeType"]);
        Assert.Equal(1, CollectCount(Tenant, CkType, "GetRtEntitiesByType@1"));
        Assert.Equal(0, CollectCount(Tenant, "System.Identity/DataPolicy", "GetRtEntitiesByType@1"));
    }

    [Fact]
    public void Observe_WithoutPipelineContext_ReportsUnknownCaller_OncePerTenantTypeAndHour()
    {
        Assert.Null(RuntimeReadScope.Current);

        _guard.Observe(Tenant, "ByType", CkType, null, null, 7);
        _guard.Observe(Tenant, "ByType", CkType, null, null, 7);
        _guard.Observe(Tenant, "ByType", "Test-1.0.0/Other", null, null, 7);

        Assert.Equal(2, _logger.Warnings.Count);
        var warning = _logger.Warnings[0];
        Assert.Equal("unknown", warning.State["NodeType"]);
        Assert.Equal("unknown", warning.State["NodePath"]);
        Assert.Equal("unknown", warning.State["PipelineId"]);
        Assert.Equal(1, CollectCount(Tenant, CkType, "unknown"));

        _time.Advance(RuntimeReadGuard.UnknownCallerInterval);
        _guard.Observe(Tenant, "ByType", CkType, null, null, 7);
        Assert.Equal(3, _logger.Warnings.Count);
    }

    /// <summary>
    ///     A logger that throws on every call - also on the debug log of the guard's own failure - never makes
    ///     Observe throw, so a successful read is never lost to its report.
    /// </summary>
    [Fact]
    public void Observe_LoggerThrows_AlsoOnTheFailureReport_NeverThrows()
    {
        var guard = new RuntimeReadGuard(() => _options, new RuntimeReadGuardMetrics(_meterFactory),
            new ThrowingLogger(), _time);

        guard.Observe(Tenant, "ByType", CkType, null, null, 7);
        using (RuntimeReadScope.BeginExecution(new RuntimeReadExecution(Tenant, "p", null, "f", "e")))
        using (RuntimeReadScope.BeginNode("GetRtEntitiesByType@1", "GetRtEntitiesByType@1", "0:node"))
        {
            guard.Observe(Tenant, "ByType", CkType, null, null, 7);
        }
    }

    /// <summary>
    ///     A full unknown-caller table keeps the throttle of its active keys: a new key is left out (counted as
    ///     dropped) instead of clearing the table, so the active keys do not warn again within the hour; once keys
    ///     expire, they are pruned and a new key is reported.
    /// </summary>
    [Fact]
    public void Observe_UnknownCallerTableFull_KeepsActiveKeys_AndDropsTheNewKey()
    {
        for (var i = 0; i < RuntimeReadGuard.MaxUnknownCallerKeys; i++)
        {
            _guard.Observe(Tenant, "ByType", "Test-1.0.0/T" + i, null, null, 1);
        }

        Assert.Equal(RuntimeReadGuard.MaxUnknownCallerKeys, _logger.Warnings.Count);

        _guard.Observe(Tenant, "ByType", "Test-1.0.0/New", null, null, 1);
        _guard.Observe(Tenant, "ByType", "Test-1.0.0/T0", null, null, 1);

        Assert.Equal(RuntimeReadGuard.MaxUnknownCallerKeys, _logger.Warnings.Count);
        Assert.Equal(1, _guard.DroppedUnknownCallerReports);

        _time.Advance(RuntimeReadGuard.UnknownCallerInterval);
        _guard.Observe(Tenant, "ByType", "Test-1.0.0/New", null, null, 1);

        Assert.Equal(RuntimeReadGuard.MaxUnknownCallerKeys + 1, _logger.Warnings.Count);
        Assert.Equal("Test-1.0.0/New", _logger.Warnings[^1].State["CkTypeId"]);
        Assert.Equal(1, _guard.DroppedUnknownCallerReports);
    }

    /// <summary>
    ///     Lease invariant (AB#9824, pooled adapters): the throttle is the guard's only tenant-keyed state; forgetting
    ///     tenant A drops exactly A's entries, so nothing of A outlives its lease and B is untouched.
    /// </summary>
    [Fact]
    public void ForgetTenant_DropsOnlyThatTenantsThrottle()
    {
        const string other = "tenant-b";
        _guard.Observe(Tenant, "ByType", CkType, null, null, 7);
        _guard.Observe(other, "ByType", CkType, null, null, 7);
        Assert.Equal(2, _logger.Warnings.Count);

        _guard.ForgetTenant("TENANT-A");

        _guard.Observe(Tenant, "ByType", CkType, null, null, 7);
        _guard.Observe(other, "ByType", CkType, null, null, 7);
        var warnings = _logger.Warnings;
        Assert.Equal(3, warnings.Count);
        Assert.Equal(Tenant, warnings[2].State["TenantId"]);

        _guard.ForgetTenant("");
        _guard.ForgetTenant("unknown-tenant");
    }

    /// <summary>
    ///     Lease invariant (AB#9824): counter series are labelled per tenant, so a read of tenant A is never counted
    ///     as, or visible under, tenant B - also when both read the same CK type in the same node type.
    /// </summary>
    [Fact]
    public void Counter_SeriesOfTwoTenants_AreSeparate_AndNeverAttributedToTheOther()
    {
        const string other = "tenant-b";
        foreach (var (tenant, executionId, reads) in new[] { (Tenant, "e1", 1), (other, "e2", 1), (other, "e3", 1) })
        {
            using var execution = RuntimeReadScope.BeginExecution(new RuntimeReadExecution(tenant, "p", null, "f",
                executionId));
            using var node = RuntimeReadScope.BeginNode("A@1", "A@1");
            for (var i = 0; i < reads; i++)
            {
                _guard.Observe(tenant, "ByType", CkType, null, null, 5);
            }
        }

        Assert.Equal(1, CollectCount(Tenant, CkType, "A@1"));
        Assert.Equal(2, CollectCount(other, CkType, "A@1"));
        Assert.All(_logger.Warnings, w => Assert.Contains(w.State["TenantId"], new object?[] { Tenant, other }));
    }

    [Fact]
    public void Counter_NewSeries_IsExportedAsZeroFirst_SoTheFirstHitIsAnIncrease()
    {
        using var execution = RuntimeReadScope.BeginExecution(new RuntimeReadExecution(Tenant, "p", null, "f", "e"));
        using var node = RuntimeReadScope.BeginNode("A@1", "A@1");
        _guard.Observe(Tenant, "ByType", CkType, null, null, 5);

        var collections = CollectSeries(2);

        Assert.Equal(0, collections[0].Single().Value);
        Assert.Equal(1, collections[1].Single().Value);
    }

    // ── Batches, series cap, dropped unknown-caller reports ─────────────────────────────────

    [Theory]
    [InlineData(100, null, 50, 1, 5000)]
    [InlineData(100, null, 50, 2, 10000)]
    [InlineData(100, 3, 50, 1, 150)]
    [InlineData(null, 20, 10, 1, 200)]
    [InlineData(int.MaxValue, 5, 1000, 2, 10000)]
    [InlineData(1000, null, int.MaxValue, 2, 1000L * int.MaxValue * 2)]
    [InlineData(10, null, 0, 1, 0)]
    public void EffectiveTake_IsThePerOriginBound_TimesOrigins_TimesDirections(int? take, int? keyCount,
        int originCount, int directions, long expected)
    {
        Assert.Equal(expected, RuntimeReadGuard.EffectiveTake(take, keyCount, originCount, directions));
    }

    [Fact]
    public void ObserveBatch_BoundedPerOrigin_OverManyOrigins_RecordsTheEffectiveSize_AndNoWarningOrUnboundedCount()
    {
        using var execution = RuntimeReadScope.BeginExecution(new RuntimeReadExecution(Tenant, "p", null, "f", "e"));
        using var node = RuntimeReadScope.BeginNode("GetAssociations@1", "GetAssociations@1");

        var recorded = CollectEffectiveTakes(() =>
        {
            _guard.ObserveBatch(Tenant, RuntimeReadKinds.AssociationTargets, CkType, 100, null, 50, 1);
            _guard.ObserveBatch(Tenant, RuntimeReadKinds.AssociationTargets, CkType, 100, null, 50, 2);
            _guard.ObserveBatch(Tenant, RuntimeReadKinds.IndirectAssociationTargets, CkType, 1000, null, 2, 1);
        });

        Assert.Empty(_logger.Warnings);
        Assert.Equal(0, CollectCount(Tenant, CkType, "GetAssociations@1"));
        Assert.Equal(new long[] { 5000, 10000, 2000 }, recorded.Select(r => r.Value));
        Assert.All(recorded, r =>
        {
            Assert.Equal(Tenant, r.Tags["tenant"]);
            Assert.Equal(CkType, r.Tags["ck_type"]);
            Assert.Equal("GetAssociations@1", r.Tags["node_type"]);
        });
        Assert.Equal(RuntimeReadKinds.IndirectAssociationTargets, recorded[2].Tags["read_kind"]);
    }

    [Fact]
    public void ObserveBatch_EffectiveSizeWithinTheLimit_RecordsNothing()
    {
        var recorded = CollectEffectiveTakes(() =>
        {
            _guard.ObserveBatch(Tenant, RuntimeReadKinds.AssociationTargets, CkType, 10, null, 100, 1);
            _guard.ObserveBatch(Tenant, RuntimeReadKinds.AssociationTargets, CkType, 250, null, 2, 2);
        });

        Assert.Empty(recorded);
        Assert.Empty(_logger.Warnings);
    }

    [Fact]
    public void ObserveBatch_UnboundedPerOrigin_IsLeftToObserve_WhichStillWarns()
    {
        // take null per origin is truly unbounded: the batch path records nothing, the unbounded path warns.
        using var execution = RuntimeReadScope.BeginExecution(new RuntimeReadExecution(Tenant, "p", null, "f", "e"));
        using var node = RuntimeReadScope.BeginNode("GetAssociations@1", "GetAssociations@1");

        var recorded = CollectEffectiveTakes(() =>
        {
            _guard.ObserveBatch(Tenant, RuntimeReadKinds.AssociationTargets, CkType, null, null, 50, 2);
            _guard.Observe(Tenant, RuntimeReadKinds.AssociationTargets, CkType, null, null, 5000);
        });

        Assert.Empty(recorded);
        Assert.Single(_logger.Warnings);
        Assert.Equal(1, CollectCount(Tenant, CkType, "GetAssociations@1"));
    }

    [Fact]
    public void ObserveBatch_SuppressedOrModeOff_RecordsNothing()
    {
        var recorded = CollectEffectiveTakes(() =>
        {
            using (RuntimeReadScope.Suppress())
            {
                _guard.ObserveBatch(Tenant, RuntimeReadKinds.AssociationTargets, CkType, 100, null, 50, 1);
            }

            _options.Mode = "Off";
            _guard.ObserveBatch(Tenant, RuntimeReadKinds.AssociationTargets, CkType, 100, null, 50, 1);
        });

        Assert.Empty(recorded);
    }

    [Fact]
    public void ObserveBatch_OutsideAnExecution_IsRecordedWithNodeTypeUnknown_WithoutWarning()
    {
        var recorded = CollectEffectiveTakes(() =>
            _guard.ObserveBatch(Tenant, RuntimeReadKinds.AssociationTargets, CkType, 500, null, 3, 1));

        Assert.Equal("unknown", Assert.Single(recorded).Tags["node_type"]);
        Assert.Empty(_logger.Warnings);
    }

    /// <summary>
    ///     Concurrent first hits of more label combinations than the cap never create more than
    ///     <see cref="RuntimeReadGuardMetrics.MaxSeries" /> series (overflow series included), and no hit is lost.
    /// </summary>
    [Fact]
    public async Task Metrics_ConcurrentFirstHits_NeverExceedMaxSeries_AndLoseNoHit()
    {
        var metrics = new RuntimeReadGuardMetrics(_meterFactory);
        const int keys = RuntimeReadGuardMetrics.MaxSeries * 3;
        const int rounds = 4;
        using var start = new ManualResetEventSlim();
        var workers = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            start.Wait();
            for (var round = 0; round < rounds; round++)
            {
                for (var i = worker; i < keys; i += 8)
                {
                    metrics.RecordUnbounded(Tenant, "Test-1.0.0/T" + i, "A@1", "warn");
                    metrics.RecordEffectiveTake(Tenant, "Test-1.0.0/T" + i, "A@1",
                        RuntimeReadKinds.AssociationTargets, 5000);
                }
            }
        })).ToArray();
        start.Set();
        await Task.WhenAll(workers);

        Assert.Equal(RuntimeReadGuardMetrics.MaxSeries, metrics.UnboundedSeriesCount);
        Assert.Equal(RuntimeReadGuardMetrics.MaxSeries, metrics.EffectiveTakeSeriesCount);

        var collections = CollectSeries(2);
        Assert.Equal(RuntimeReadGuardMetrics.MaxSeries, collections[1].Count);
        Assert.Equal((long)keys * rounds, collections[1].Sum(m => m.Value));
        Assert.Contains(collections[1], m => Equals(m.Tags["tenant"], RuntimeReadGuardMetrics.OtherLabelValue));
    }

    [Fact]
    public void DroppedUnknownCallerReports_AreExportedAsACounter()
    {
        Assert.Equal(0, CollectDropped());

        for (var i = 0; i <= RuntimeReadGuard.MaxUnknownCallerKeys + 1; i++)
        {
            _guard.Observe(Tenant, "ByType", "Test-1.0.0/T" + i, null, null, 1);
        }

        Assert.Equal(2, _guard.DroppedUnknownCallerReports);
        Assert.Equal(2, CollectDropped());
    }

    /// <summary>
    ///     The effective-take histogram advises buckets from MaxTake upwards: the SDK default ends at 10,000 and would
    ///     put every large batch into two or three buckets.
    /// </summary>
    [Fact]
    public void EffectiveTakeHistogram_AdvisesBucketsAboveMaxTake()
    {
        Histogram<long>? histogram = null;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, _) =>
        {
            if (instrument.Name == RuntimeReadGuardMetrics.EffectiveTakeMetricName &&
                _meterFactory.Owns(instrument.Meter))
            {
                histogram = instrument as Histogram<long>;
            }
        };
        listener.Start();

        Assert.NotNull(histogram);
        var boundaries = histogram.Advice?.HistogramBucketBoundaries;
        Assert.NotNull(boundaries);
        Assert.Equal(RuntimeReadGuardOptions.DefaultMaxTake, boundaries[0]);
        Assert.Equal(boundaries.OrderBy(b => b), boundaries);
        Assert.True(boundaries[^1] >= 1_000_000);
    }

    private long CollectDropped()
    {
        long? value = null;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == RuntimeReadGuardMetrics.DroppedUnknownCallerMetricName &&
                _meterFactory.Owns(instrument.Meter))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, v, _, _) => value = (value ?? 0) + v);
        listener.Start();
        listener.RecordObservableInstruments();
        return Assert.NotNull(value);
    }

    private List<(long Value, Dictionary<string, object?> Tags)> CollectEffectiveTakes(Action action)
    {
        var result = new List<(long, Dictionary<string, object?>)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == RuntimeReadGuardMetrics.EffectiveTakeMetricName &&
                _meterFactory.Owns(instrument.Meter))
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

            lock (result)
            {
                result.Add((value, dict));
            }
        });
        listener.Start();
        action();
        return result;
    }

    private long CollectCount(string tenant, string ckType, string nodeType)
    {
        // The first collection publishes new series as 0; the second has the real value.
        var collections = CollectSeries(2);
        return collections[1]
            .Where(m => Equals(m.Tags["tenant"], tenant) && Equals(m.Tags["ck_type"], ckType) &&
                        Equals(m.Tags["node_type"], nodeType) && Equals(m.Tags["mode"], "warn"))
            .Sum(m => m.Value);
    }

    private List<List<(long Value, Dictionary<string, object?> Tags)>> CollectSeries(int times)
    {
        var result = new List<List<(long, Dictionary<string, object?>)>>();
        List<(long, Dictionary<string, object?>)>? current = null;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == RuntimeReadGuardMetrics.UnboundedMetricName &&
                _meterFactory.Owns(instrument.Meter))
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
        for (var i = 0; i < times; i++)
        {
            current = new List<(long, Dictionary<string, object?>)>();
            listener.RecordObservableInstruments();
            result.Add(current);
        }

        return result;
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

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class ThrowingLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            throw new InvalidOperationException("logger down");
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
