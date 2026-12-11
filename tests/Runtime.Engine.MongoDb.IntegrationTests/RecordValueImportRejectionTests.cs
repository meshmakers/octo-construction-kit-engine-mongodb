using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Collections;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;

using TestCkModel.Generated.Test.v1;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests;

/// <summary>
///     Since engine 0.1.2612.10011 an import refuses a value for a Record attribute that is not
///     a readable record, instead of dropping it silently. These tests run that refusal against MongoDB: a seed with
///     a plain-text value for <c>Test/Contacts.Name</c>, and a seed whose record carries a member that does not belong to
///     the record. Each import fails and writes no entity of the seed, not even the valid entity listed before the bad
///     one.
/// </summary>
[Collection(ImportTestCkModelCollection.Name)]
public class RecordValueImportRejectionTests(ImportTestCkModelFixture fixture)
{
    private static readonly OctoObjectId ContinentId = new("66803ecf4aa85720dda96b01");
    private static readonly OctoObjectId CustomerId = new("66803ecf4aa85720dda96b02");

    // A valid entity first, then the customer whose Name carries the given value: a partial write would leave the
    // continent (or the customer without its Name) behind.
    private static string SeedWithCustomerName(string nameValueYaml) => $$"""
        $schema: https://schemas.meshmakers.cloud/runtime-model.schema.json
        dependencies:
          - Test-1.0.0
        entities:
          - rtId: {{ContinentId}}
            ckTypeId: Test/Continent
            attributes:
              - id: Test/Name
                value: Europe
          - rtId: {{CustomerId}}
            ckTypeId: Test/Customer
            attributes:
              - id: Test/Contacts.Name
                value:{{nameValueYaml}}
        """;

    private const string PlainTextName = " Customer 1";

    private const string RecordWithForeignMember = """

                          ckRecordId: Test/ContactName
                          attributes:
                            - id: Test/Contacts.Street
                              value: Main Street 1
        """;

    private const string ValidName = """

                          ckRecordId: Test/ContactName
                          attributes:
                            - id: Test/Contacts.LastName
                              value: Customer 1
        """;

    private async Task<ITenantRepository> StartAsync()
    {
        await fixture.ClearCollectionAsync();
        var repository = fixture.GetSystemContext().GetTenantRepository();
        // The import command validates against the CK cache directly; warm it like any real caller.
        await repository.GetCkTypeGraphAsync(TestCkIds.RtCkCustomerTypeId);
        return repository;
    }

    private Task ImportAsync(IRuntimeRepository repository, string model) =>
        fixture.GetService<IImportRtModelCommand>().ImportTextAsync(repository, model, ImportStrategy.Insert);

    private static async Task AssertNothingWrittenAsync(ITenantRepository repository)
    {
        using var session = await repository.GetSessionAsync();
        Assert.Null(await repository.GetRtEntityByRtIdAsync(session,
            new RtEntityId(TestCkIds.RtCkContinentTypeId, ContinentId)));
        Assert.Null(await repository.GetRtEntityByRtIdAsync(session,
            new RtEntityId(TestCkIds.RtCkCustomerTypeId, CustomerId)));
    }

    [Fact]
    public async Task Import_PlainTextForRecordAttribute_IsRefusedAndWritesNothing()
    {
        var repository = await StartAsync();

        var exception = await Assert.ThrowsAnyAsync<Exception>(() =>
            ImportAsync(repository, SeedWithCustomerName(PlainTextName)));

        Assert.Contains("is a Record, but the value is not a readable record", exception.Message);
        Assert.Contains("Nothing was written", exception.Message);
        await AssertNothingWrittenAsync(repository);
    }

    [Fact]
    public async Task Import_RecordWithForeignMember_IsRefusedAndWritesNothing()
    {
        var repository = await StartAsync();

        var exception = await Record.ExceptionAsync(() =>
            ImportAsync(repository, SeedWithCustomerName(RecordWithForeignMember)));

        Assert.NotNull(exception);
        Assert.Contains("Attribute 'Test/Contacts.Street' does not exist at", exception.Message);
        await AssertNothingWrittenAsync(repository);
    }

    // Control: the same seed with a readable record imports both entities, so the refusals above come from the
    // value and not from the seed around it.
    [Fact]
    public async Task Import_ReadableRecordForRecordAttribute_WritesBothEntities()
    {
        var repository = await StartAsync();

        await ImportAsync(repository, SeedWithCustomerName(ValidName));

        using var session = await repository.GetSessionAsync();
        Assert.NotNull(await repository.GetRtEntityByRtIdAsync(session,
            new RtEntityId(TestCkIds.RtCkContinentTypeId, ContinentId)));
        Assert.NotNull(await repository.GetRtEntityByRtIdAsync(session,
            new RtEntityId(TestCkIds.RtCkCustomerTypeId, CustomerId)));
    }
}
