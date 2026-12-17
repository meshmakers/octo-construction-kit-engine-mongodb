using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb.Generic;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using MongoDB.Driver;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     AB#9629: the optional <see cref="OctoSystemConfiguration.HeartbeatIntervalMs" />. Absent, the live driver client
///     of both repository clients keeps the driver's default heartbeat interval (production behaviour unchanged);
///     set, both carry the configured interval. Values outside 500..3,600,000 ms fail when the option is bound.
///     <para>
///         No database is involved: the driver creates a <see cref="MongoClient" /> without connecting
///         (server monitoring runs in the background and is disposed at the end of each test).
///     </para>
/// </summary>
public class MongoRepositoryClientHeartbeatIntervalTests
{
    private const string DatabaseName = "heartbeat_interval_test";

    private static readonly TimeSpan DriverDefaultHeartbeatInterval =
        MongoClientSettings.FromUrl(new MongoUrl("mongodb://localhost:27017")).HeartbeatInterval;

    [Fact]
    public void Absent_BothRepositoryClients_KeepTheDriverDefault()
    {
        var configuration = CreateConfiguration(heartbeatIntervalMs: null);

        Assert.Equal(DriverDefaultHeartbeatInterval, AdminClientHeartbeatInterval(configuration));
        Assert.Equal(DriverDefaultHeartbeatInterval, UserClientHeartbeatInterval(configuration));
    }

    [Theory]
    [InlineData(OctoSystemConfiguration.MinHeartbeatIntervalMs)]
    [InlineData(2_500)]
    public void Set_BothRepositoryClients_UseTheConfiguredInterval(int heartbeatIntervalMs)
    {
        var configuration = CreateConfiguration(heartbeatIntervalMs);
        var expected = TimeSpan.FromMilliseconds(heartbeatIntervalMs);
        Assert.NotEqual(DriverDefaultHeartbeatInterval, expected);

        Assert.Equal(expected, AdminClientHeartbeatInterval(configuration));
        Assert.Equal(expected, UserClientHeartbeatInterval(configuration));
    }

    [Fact]
    public void CreateClientSettings_WithoutInterval_KeepsTheUrlsInterval()
    {
        var url = new MongoUrl("mongodb://localhost:27017/?heartbeatFrequencyMS=7000");

        Assert.Equal(TimeSpan.FromSeconds(7), MongoRepositoryClient.CreateClientSettings(url).HeartbeatInterval);
        Assert.Equal(TimeSpan.FromMilliseconds(500),
            MongoRepositoryClient.CreateClientSettings(url, 500).HeartbeatInterval);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(OctoSystemConfiguration.MinHeartbeatIntervalMs - 1)]
    [InlineData(OctoSystemConfiguration.MaxHeartbeatIntervalMs + 1)]
    public void OutOfRange_IsRefused_NamingTheOption(int heartbeatIntervalMs)
    {
        var configuration = new OctoSystemConfiguration();

        var exception = Assert.Throws<ConfigurationErrorException>(() =>
            configuration.HeartbeatIntervalMs = heartbeatIntervalMs);

        Assert.Contains(nameof(OctoSystemConfiguration.HeartbeatIntervalMs), exception.Message);
        Assert.Null(configuration.HeartbeatIntervalMs);
    }

    [Fact]
    public void Null_ResetsToTheDriverDefault()
    {
        var configuration = new OctoSystemConfiguration { HeartbeatIntervalMs = 1_000 };

        configuration.HeartbeatIntervalMs = null;

        Assert.Null(configuration.HeartbeatIntervalMs);
    }

    private static OctoSystemConfiguration CreateConfiguration(int? heartbeatIntervalMs)
    {
        // Placeholder credentials: the admin client refuses to build a URL without them. Nothing connects.
        return new OctoSystemConfiguration
        {
            DatabaseHost = "localhost:27017",
            AdminUser = "heartbeat-test-admin",
            AdminUserPassword = "heartbeat-test-placeholder",
            DatabaseUser = "heartbeat-test-{0}",
            DatabaseUserPassword = "heartbeat-test-placeholder",
            ReplicaSetName = "rs",
            HeartbeatIntervalMs = heartbeatIntervalMs
        };
    }

    private static TimeSpan AdminClientHeartbeatInterval(OctoSystemConfiguration configuration)
    {
        using var provider = BuildServiceProvider();
        var client = new AdminMongoRepositoryClient(NullLogger<AdminMongoRepositoryClient>.Instance,
            Options.Create(configuration), provider, DatabaseName);
        try
        {
            return client.ClientSettings.HeartbeatInterval;
        }
        finally
        {
            client.Dispose();
        }
    }

    private static TimeSpan UserClientHeartbeatInterval(OctoSystemConfiguration configuration)
    {
        using var provider = BuildServiceProvider();
        var client = new UserMongoRepositoryClient(NullLogger<UserMongoRepositoryClient>.Instance,
            Options.Create(configuration), provider, DatabaseName);
        try
        {
            return client.ClientSettings.HeartbeatInterval;
        }
        finally
        {
            client.Dispose();
        }
    }

    private static ServiceProvider BuildServiceProvider()
    {
        // The Client getter resolves the command-observability dependencies from the provider.
        var services = new ServiceCollection();
        services.AddLogging(loggingBuilder => loggingBuilder.ClearProviders());
        services.AddOptions<OctoSystemConfiguration>();
        return services.BuildServiceProvider();
    }
}
