using System;
using System.Collections.Generic;
using Meshmakers.Octo.Runtime.Engine.Configuration;
using Meshmakers.Octo.Runtime.Engine.Configuration.DependencyInjection;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.UnitTests.RuntimeQueries;

/// <summary>
///     AB#10713: the fail-closed fallback of an unbindable section through the real container of a host that calls
///     <c>AddRuntimeReadGuard()</c> and binds the section from its root <see cref="IConfiguration" />: the container
///     must hand the host's configuration to the guard, otherwise an Enforce section that cannot be bound would fall
///     back to Warn without caps.
/// </summary>
public sealed class RuntimeReadGuardRegistrationTests
{
    private const string Tenant = "tenant-a";
    private const string CkType = "Test-1.0.0/Meter";
    private const string Node = "GetRtEntitiesByType@1";
    private const string Path = "PipelineExecution/GetRtEntitiesByType@1";

    private static ServiceProvider Build(Dictionary<string, string?> values, bool registerConfiguration = true)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        if (registerConfiguration)
        {
            services.AddSingleton<IConfiguration>(configuration);
        }

        services.AddLogging();
        services.AddOptions<RuntimeReadGuardOptions>()
            .Configure(options => configuration.GetSection(RuntimeReadGuardOptions.SectionName).Bind(options));
        new OptInBuilder(services).AddRuntimeReadGuard();
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData("250.5")]
    [InlineData("abc")]
    [InlineData("3000000000")]
    public void UnbindableSection_Enforce_ThroughTheContainer_FailsClosed(string defaultTake)
    {
        using var provider = Build(new Dictionary<string, string?>
        {
            ["RuntimeReadGuard:Mode"] = "Enforce",
            ["RuntimeReadGuard:MaxTake"] = "400",
            ["RuntimeReadGuard:DefaultTake"] = defaultTake
        });
        var policy = provider.GetRequiredService<RuntimeReadCapPolicy>();

        var withoutTake = policy.Apply(Tenant, CkType, Node, Path, null);
        var aboveLimit = policy.Apply(Tenant, CkType, Node, Path, 401);
        var atLimit = policy.Apply(Tenant, CkType, Node, Path, 400);

        Assert.Equal(RuntimeReadGuardMode.Enforce, withoutTake.Mode);
        Assert.Equal(RuntimeReadCapOutcome.Refused, withoutTake.Outcome);
        Assert.Equal(400, withoutTake.Limit);
        Assert.Equal(RuntimeReadCapOutcome.Refused, aboveLimit.Outcome);
        Assert.Equal(RuntimeReadCapOutcome.Unchanged, atLimit.Outcome);
    }

    [Fact]
    public void UnbindableSection_Warn_ThroughTheContainer_RunsUnchanged()
    {
        using var provider = Build(new Dictionary<string, string?>
        {
            ["RuntimeReadGuard:Mode"] = "Warn",
            ["RuntimeReadGuard:DefaultTake"] = "250.5"
        });
        var policy = provider.GetRequiredService<RuntimeReadCapPolicy>();

        var decision = policy.Apply(Tenant, CkType, Node, Path, null);

        Assert.Equal(RuntimeReadGuardMode.Warn, decision.Mode);
        Assert.Equal(RuntimeReadCapOutcome.Unchanged, decision.Outcome);
    }

    [Fact]
    public void UnbindableSection_HostWithoutConfiguration_RunsAsWarn_AsDocumented()
    {
        using var provider = Build(new Dictionary<string, string?>
        {
            ["RuntimeReadGuard:Mode"] = "Enforce",
            ["RuntimeReadGuard:DefaultTake"] = "250.5"
        }, registerConfiguration: false);
        var policy = provider.GetRequiredService<RuntimeReadCapPolicy>();

        Assert.Equal(RuntimeReadGuardMode.Warn, policy.Apply(Tenant, CkType, Node, Path, null).Mode);
    }

    private sealed class OptInBuilder(IServiceCollection services) : IRuntimeEngineBuilder
    {
        public IServiceCollection Services { get; } = services;

        public IRuntimeEngineBuilder AddLocalRuntimeRepository(
            Action<LocalRuntimeRepositoryConfiguration>? setupRepositoryConfigurationAction = null) =>
            throw new NotSupportedException();
    }
}
