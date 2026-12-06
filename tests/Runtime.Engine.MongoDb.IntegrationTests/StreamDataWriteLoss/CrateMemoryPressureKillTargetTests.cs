using DotNet.Testcontainers.Containers;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.StreamDataWriteLoss;

/// <summary>
///     The target of the stress clean-up's <c>KILL ALL</c>, without a container: only the fixture's own running container,
///     by its host name and mapped port; any other container state refuses before a connection is opened.
/// </summary>
public class CrateMemoryPressureKillTargetTests
{
    [Theory]
    [InlineData(TestcontainersStates.Undefined)]
    [InlineData(TestcontainersStates.Created)]
    [InlineData(TestcontainersStates.Restarting)]
    [InlineData(TestcontainersStates.Paused)]
    [InlineData(TestcontainersStates.Exited)]
    [InlineData(TestcontainersStates.Dead)]
    public void AContainerThatIsNotRunning_RefusesTheKill(TestcontainersStates state)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            CrateMemoryPressureFixture.KillTargetConnectionString(state, "localhost", 55432));

        Assert.Contains("KILL ALL is not sent", error.Message);
        Assert.Contains(state.ToString(), error.Message);
    }

    [Fact]
    public void ARunningContainer_IsReachedByItsOwnHostNameAndMappedPort()
    {
        var connectionString = CrateMemoryPressureFixture.KillTargetConnectionString(
            TestcontainersStates.Running, "docker-host.test", 55432);

        Assert.Equal("Host=docker-host.test;Port=55432;Username=crate;SSL Mode=Prefer;Pooling=false", connectionString);
    }
}
