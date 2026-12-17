using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.CkModelImportGuard;
using Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.Fixtures;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb.Generic;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.PreDocumentModifications;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;
using MongoDB.Driver;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.AutoIncrement;

/// <summary>
///     The gap report of a number range per fiscal year (<see cref="ITenantRepository.GetNumberRangeGapReportAsync" />)
///     against a real MongoDB, in throwaway child tenants. Model: <c>GapReportTest/Invoice</c> with the enum
///     <c>DocumentState</c> (Draft = 0, Released = 1, Cancelled = 2) and a String <c>Number</c> from the fiscal-year
///     range "GapInvoiceNumber" (<c>RE-{yyyy}-{counter:D5}</c>, released values Released and Cancelled); the type
///     declares the index on <c>Number</c>, as a document model must. <c>GapReportTest/Note</c> has an Int
///     <c>Number</c> from the range "GapNoteNumber" without periods and without release configuration.
///     Documents and counters of a fiscal year that has not begun yet are seeded straight into the collections (the
///     allocator numbers only the current fiscal year); one test numbers through the allocator.
/// </summary>
[Collection(AutoIncrementReleaseCollection.Name)]
public class NumberRangeGapReportTests(CkModelImportGuardFixture fixture)
{
    private const string InvoiceRange = "GapInvoiceNumber";
    private const string NoteRange = "GapNoteNumber";
    private const string LedgerRange = "GapLedgerNumber";
    private const string LedgerCollection = "RtEntity_GapReportTestLedger";
    private const string InvoiceCollection = "RtEntity_GapReportTestInvoice";
    private const string Vienna = "Europe/Vienna";
    private const int Draft = 0;
    private const int Released = 1;
    private const int Cancelled = 2;

    private static readonly RtCkId<CkTypeId> InvoiceTypeId = new("GapReportTest/Invoice");
    private static readonly RtCkId<CkTypeId> NoteTypeId = new("GapReportTest/Note");
    private static readonly RtCkId<CkTypeId> LedgerTypeId = new("GapReportTest/Ledger");

    /// <summary>A range with released numbers 1..10 for fiscal year 2027 lists no missing and no duplicate number.</summary>
    [Fact]
    public async Task CleanRange_ListsNoMissingAndNoDuplicateNumber()
    {
        await WithTenantAsync("gapclean", async (repository, database) =>
        {
            await InsertInvoiceRangeAsync(repository, database, (2027, 10));
            for (var i = 1; i <= 10; i++)
            {
                await SeedInvoiceAsync(database, Number(2027, i), i % 2 == 0 ? Cancelled : Released);
            }

            var report = await ReportAsync(repository, InvoiceRange, 2027);

            Assert.Equal(2027, report.FiscalYear);
            Assert.Equal(1, report.StartValue);
            Assert.Equal(10, report.CurrentValue);
            Assert.Equal(10, report.DocumentCount);
            Assert.Empty(report.Missing);
            Assert.Empty(report.Duplicates);
            Assert.Empty(report.Irregular);
        });
    }

    /// <summary>
    ///     A seeded gap (4 missing) and a seeded duplicate (7 twice, inserted bypassing the allocator): 4 is listed as
    ///     missing and 7 as duplicate with both document ids.
    /// </summary>
    [Fact]
    public async Task SeededGapAndDuplicate_AreListed_WithBothDocumentIds()
    {
        await WithTenantAsync("gapseed", async (repository, database) =>
        {
            await InsertInvoiceRangeAsync(repository, database, (2027, 10));
            var seven = new List<OctoObjectId>();
            for (var i = 1; i <= 10; i++)
            {
                if (i == 4)
                {
                    continue;
                }

                var id = await SeedInvoiceAsync(database, Number(2027, i), Released);
                if (i == 7)
                {
                    seven.Add(id);
                }
            }

            seven.Add(await SeedInvoiceAsync(database, Number(2027, 7), Released));

            var report = await ReportAsync(repository, InvoiceRange, 2027);

            var gap = Assert.Single(report.Missing);
            Assert.Equal((4, 4, "RE-2027-00004"), (gap.From, gap.To, gap.FromNumber));
            var duplicate = Assert.Single(report.Duplicates);
            Assert.Equal(7, duplicate.SequenceValue);
            Assert.Equal("RE-2027-00007", duplicate.Number);
            Assert.Equal(seven.Select(s => s.ToString()).Order(StringComparer.Ordinal),
                duplicate.Documents.Select(d => d.RtId.ToString()).Order(StringComparer.Ordinal));
            Assert.All(duplicate.Documents, d => Assert.Equal(InvoiceTypeId.FullName, d.CkTypeId.FullName));
            Assert.Equal(10, report.DocumentCount);
            Assert.Empty(report.Irregular);
        });
    }

    /// <summary>Two fiscal years: the report is per fiscal year and does not mix them.</summary>
    [Fact]
    public async Task TwoFiscalYears_AreReportedSeparately()
    {
        await WithTenantAsync("gapyears", async (repository, database) =>
        {
            await InsertInvoiceRangeAsync(repository, database, (2027, 3), (2028, 2));
            foreach (var i in new[] { 1, 2, 3 })
            {
                await SeedInvoiceAsync(database, Number(2027, i), Released);
            }

            await SeedInvoiceAsync(database, Number(2028, 1), Released);

            var year2027 = await ReportAsync(repository, InvoiceRange, 2027);
            var year2028 = await ReportAsync(repository, InvoiceRange, 2028);

            Assert.Equal((3, 3L), (year2027.DocumentCount, year2027.CurrentValue));
            Assert.Empty(year2027.Missing);
            Assert.Empty(year2027.Duplicates);
            Assert.Equal((1, 2L), (year2028.DocumentCount, year2028.CurrentValue));
            var gap = Assert.Single(year2028.Missing);
            Assert.Equal((2, 2, "RE-2028-00002"), (gap.From, gap.To, gap.FromNumber));
            Assert.Empty(year2028.Duplicates);

            // A fiscal year without a period has handed out nothing: nothing is missing.
            var year2029 = await ReportAsync(repository, InvoiceRange, 2029);
            Assert.Equal((0, 0L), (year2029.DocumentCount, year2029.CurrentValue));
            Assert.Empty(year2029.Missing);
        });
    }

    /// <summary>Drafts without a number are not counted as gaps; a document whose number is not released is not read.</summary>
    [Fact]
    public async Task Drafts_AreNotCounted()
    {
        await WithTenantAsync("gapdraft", async (repository, database) =>
        {
            await InsertInvoiceRangeAsync(repository, database, (2027, 3));
            foreach (var i in new[] { 1, 2, 3 })
            {
                await SeedInvoiceAsync(database, Number(2027, i), Released);
            }

            await SeedInvoiceAsync(database, null, Draft);
            await SeedInvoiceAsync(database, null, Draft);
            // A draft carrying a number (seeded; the allocator never writes one) is not a released document.
            await SeedInvoiceAsync(database, Number(2027, 2), Draft);

            var report = await ReportAsync(repository, InvoiceRange, 2027);

            Assert.Equal(3, report.DocumentCount);
            Assert.Empty(report.Missing);
            Assert.Empty(report.Duplicates);
            Assert.Empty(report.Irregular);
        });
    }

    /// <summary>Numbers outside the interval and numbers without the range's format are listed as irregular.</summary>
    [Fact]
    public async Task NumbersOutsideTheIntervalOrFormat_AreIrregular()
    {
        await WithTenantAsync("gapirreg", async (repository, database) =>
        {
            await InsertInvoiceRangeAsync(repository, database, (2027, 2));
            await SeedInvoiceAsync(database, Number(2027, 1), Released);
            await SeedInvoiceAsync(database, Number(2027, 2), Released);
            var above = await SeedInvoiceAsync(database, Number(2027, 5), Released);
            var padded = await SeedInvoiceAsync(database, "RE-2027-0001", Released);

            var report = await ReportAsync(repository, InvoiceRange, 2027);

            Assert.Empty(report.Missing);
            Assert.Equal(2, report.IrregularCount);
            Assert.Contains(report.Irregular, i => i.Document.RtId == above && i.SequenceValue == 5);
            Assert.Contains(report.Irregular, i => i.Document.RtId == padded && i.SequenceValue == null &&
                                                   i.Number == "RE-2027-0001");
        });
    }

    /// <summary>
    ///     The documents are read through the index the document model declares on the number attribute: the winning
    ///     plan of the report's aggregation is an IXSCAN of that index, bounded to the fiscal year's prefix, without a
    ///     COLLSCAN. The plan is written to the test output as the evidence.
    /// </summary>
    [Fact]
    public async Task Report_ReadsThroughTheIndexOnTheNumberAttribute()
    {
        await WithTenantAsync("gapindex", async (repository, database) =>
        {
            await InsertInvoiceRangeAsync(repository, database, (2027, 3));
            for (var i = 1; i <= 3; i++)
            {
                await SeedInvoiceAsync(database, Number(2027, i), Released);
            }

            var indexes = await (await database.GetCollection<BsonDocument>(InvoiceCollection).Indexes
                .ListAsync(TestContext.Current.CancellationToken)).ToListAsync(TestContext.Current.CancellationToken);
            Assert.Contains(indexes, i => i["key"].AsBsonDocument.Contains("attributes.number"));

            var tenantId = database.DatabaseNamespace.DatabaseName;
            var dataSource = new MongoDbRepositoryDataSource(NullLogger<MongoDbRepositoryDataSource>.Instance,
                fixture.GetService<IAdminRepositoryAccess>().GetRepositoryClient(tenantId), tenantId, tenantId);
            var ckCache = fixture.GetService<ICkCacheService>();
            var query = new NumberRangeGapReportQuery(repository.TenantId, ckCache, dataSource,
                _ => Task.FromResult<Contracts.DataPermissions.RtDataSecurityQueryFilter?>(null));
            var source = Assert.Single(query.GetSources(InvoiceRange, await ReleaseOfTheInvoiceRangeAsync(repository)));
            Assert.True(AutoIncrementNumberFormat.TryParse("RE-{yyyy}-{counter:D5}", out var format, out _));
            var filter = await query.BuildFilterAsync(source, format.CreateReader(2027), null);
            var pipeline = NumberRangeGapReportQuery.BuildPipeline(source, filter)
                .Render(new RenderArgs<RtEntity>(source.Collection.DocumentSerializer,
                    source.Collection.Settings.SerializerRegistry));

            var explain = await database.RunCommandAsync<BsonDocument>(new BsonDocument
            {
                {
                    "explain", new BsonDocument
                    {
                        { "aggregate", InvoiceCollection }, { "pipeline", new BsonArray(pipeline.Documents) },
                        { "cursor", new BsonDocument() }
                    }
                },
                { "verbosity", "queryPlanner" }
            }, cancellationToken: TestContext.Current.CancellationToken);
            TestContext.Current.TestOutputHelper?.WriteLine(explain.ToJson(new JsonWriterSettings { Indent = true }));

            var stages = Stages(explain).ToList();
            Assert.DoesNotContain(stages, s => s.GetValue("stage", "").AsString == "COLLSCAN");
            var scan = Assert.Single(stages, s => s.GetValue("stage", "").AsString == "IXSCAN");
            Assert.True(scan["keyPattern"].AsBsonDocument.Contains("attributes.number"), scan.ToJson());
            var bounds = scan["indexBounds"]["attributes.number"].AsBsonArray.Select(b => b.AsString).ToList();
            Assert.Contains(bounds, b => b.StartsWith("[\"RE-2027-\"", StringComparison.Ordinal));
        });
    }

    /// <summary>Numbers handed out by the allocator on release give a clean report for the current fiscal year.</summary>
    [Fact]
    public async Task NumbersOfTheAllocator_GiveACleanReport()
    {
        await WithTenantAsync("gapalloc", async (repository, database) =>
        {
            await InsertInvoiceRangeAsync(repository, database);
            await ApplyAsync(repository, Insert(Invoice(Released)), Insert(Invoice(Released)), Insert(Invoice(Draft)),
                Insert(Invoice(Released)));
            var year = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById(Vienna))
                .Year;

            var report = await ReportAsync(repository, InvoiceRange, year);

            Assert.Equal((3, 1L, 3L), (report.DocumentCount, report.StartValue, report.CurrentValue));
            Assert.Empty(report.Missing);
            Assert.Empty(report.Duplicates);
            Assert.Empty(report.Irregular);
        });
    }

    /// <summary>
    ///     A range without periods (Int numbers, numbered on insert) is reported without a fiscal year; a fiscal year is
    ///     refused for it, and a fiscal-year range refuses a report without one. An unknown range answers null.
    /// </summary>
    [Fact]
    public async Task RangeWithoutPeriods_IsReportedWithoutAFiscalYear()
    {
        await WithTenantAsync("gapnote", async (repository, database) =>
        {
            await InsertInvoiceRangeAsync(repository, database, (2027, 1));
            var counter = await repository.CreateTransientRtEntityAsync<RtAutoIncrement>();
            counter.RtId = OctoObjectId.GenerateNewId();
            counter.RtWellKnownName = NoteRange;
            counter.CurrentValue = 0;
            counter.End = 99999;
            await ApplyAsync(repository, Insert(counter));
            var notes = Enumerable.Range(0, 4).Select(_ => new RtEntity(NoteTypeId, OctoObjectId.GenerateNewId(),
                new Dictionary<string, object?> { ["Title"] = "note" })).ToList();
            await ApplyAsync(repository, notes.Select(Insert).ToArray());
            // The third note is gone from the collection: its number 3 is missing.
            await database.GetCollection<BsonDocument>("RtEntity_GapReportTestNote").DeleteOneAsync(
                new BsonDocument("attributes.number", new BsonDocument("$in", new BsonArray { 3, 3L })),
                TestContext.Current.CancellationToken);

            var report = await ReportAsync(repository, NoteRange, null);

            Assert.Null(report.FiscalYear);
            Assert.Equal((3, 4L), (report.DocumentCount, report.CurrentValue));
            var gap = Assert.Single(report.Missing);
            Assert.Equal((3, 3, "3"), (gap.From, gap.To, gap.FromNumber));

            using var session = await repository.GetSessionAsync();
            await Assert.ThrowsAsync<ArgumentException>(() =>
                repository.GetNumberRangeGapReportAsync(session, NoteRange, 2027,
                    TestContext.Current.CancellationToken));
            await Assert.ThrowsAsync<ArgumentException>(() =>
                repository.GetNumberRangeGapReportAsync(session, InvoiceRange, null,
                    TestContext.Current.CancellationToken));
            Assert.Null(await repository.GetNumberRangeGapReportAsync(session, "NoSuchRange", null,
                TestContext.Current.CancellationToken));
        });
    }

    /// <summary>
    ///     With the year after the counter (<c>RE-{counter:D5}-{yyyy}</c>) the prefix does not hold the year, so the
    ///     report of 2027 reads the numbers of 2028 too: they are neither counted nor irregular there, while a malformed
    ///     number of 2027 stays irregular in 2027 only.
    /// </summary>
    [Fact]
    public async Task YearAfterTheCounter_NumbersOfAnotherFiscalYear_AreNotIrregular()
    {
        await WithTenantAsync("gapyearlast", async (repository, database) =>
        {
            await InsertInvoiceRangeAsync(repository, database, "RE-{counter:D5}-{yyyy}", (2027, 2), (2028, 1));
            await SeedInvoiceAsync(database, "RE-00001-2027", Released);
            await SeedInvoiceAsync(database, "RE-00002-2027", Released);
            await SeedInvoiceAsync(database, "RE-00001-2028", Released);
            var malformed = await SeedInvoiceAsync(database, "RE-0003-2027", Released);

            var year2027 = await ReportAsync(repository, InvoiceRange, 2027);
            var year2028 = await ReportAsync(repository, InvoiceRange, 2028);

            Assert.Equal(3, year2027.DocumentCount);
            Assert.Empty(year2027.Missing);
            Assert.Empty(year2027.Duplicates);
            var irregular = Assert.Single(year2027.Irregular);
            Assert.Equal((malformed, "RE-0003-2027"), (irregular.Document.RtId, irregular.Number));
            Assert.Equal(1, year2027.IrregularCount);

            Assert.Equal(1, year2028.DocumentCount);
            Assert.Empty(year2028.Missing);
            Assert.Empty(year2028.Irregular);
        });
    }

    /// <summary>
    ///     A range without periods with String numbers reads every numbered document, not only those with the format's
    ///     prefix: a malformed number such as <c>BROKEN</c> is irregular and counted.
    /// </summary>
    [Fact]
    public async Task RangeWithoutPeriods_StringNumberWithoutThePrefix_IsIrregular()
    {
        await WithTenantAsync("gapflat", async (repository, database) =>
        {
            await InsertPeriodFreeInvoiceRangeAsync(repository, "N-{0:D5}", 2);
            await SeedInvoiceAsync(database, "N-00001", Released);
            await SeedInvoiceAsync(database, "N-00002", Released);
            var broken = await SeedInvoiceAsync(database, "BROKEN", Released);

            var report = await ReportAsync(repository, InvoiceRange, null);

            Assert.Equal(3, report.DocumentCount);
            Assert.Empty(report.Missing);
            var irregular = Assert.Single(report.Irregular);
            Assert.Equal((broken, "BROKEN", (long?)null),
                (irregular.Document.RtId, irregular.Number, irregular.SequenceValue));
        });
    }

    /// <summary>
    ///     A legacy format whose specifier writes more than digits (<c>{0:N0}</c> writes a group separator) cannot be
    ///     read back: the report refuses it instead of listing every number from 1,000 on as irregular and missing.
    /// </summary>
    [Fact]
    public async Task LegacyFormatWithAGroupSeparator_IsRefused()
    {
        await WithTenantAsync("gapgroup", async (repository, database) =>
        {
            await InsertPeriodFreeInvoiceRangeAsync(repository, "INV-{0:N0}", 1);
            await SeedInvoiceAsync(database, "INV-1", Released);

            using var session = await repository.GetSessionAsync();
            var refused = await Assert.ThrowsAsync<AutoIncrementFailedException>(() =>
                repository.GetNumberRangeGapReportAsync(session, InvoiceRange, null,
                    TestContext.Current.CancellationToken));
            Assert.Contains("cannot read its numbers back", refused.Message, StringComparison.Ordinal);
        });
    }

    /// <summary>
    ///     Every second number missing: the report lists the lowest <see cref="NumberRangeGapReportLimits.MaxMissing" />
    ///     missing intervals and says that there are more, instead of building one entry per missing number.
    /// </summary>
    [Fact]
    public async Task ManyMissingIntervals_AreBounded_AndTheReportSaysSo()
    {
        await WithTenantAsync("gapmany", async (repository, database) =>
        {
            const int documents = NumberRangeGapReportLimits.MaxMissing + 1;
            await InsertInvoiceRangeAsync(repository, database, (2027, 2L * documents + 1));
            await SeedInvoicesAsync(database, Enumerable.Range(1, documents).Select(i => Number(2027, 2L * i)));

            var report = await ReportAsync(repository, InvoiceRange, 2027);

            Assert.Equal(documents, report.DocumentCount);
            Assert.Equal(NumberRangeGapReportLimits.MaxMissing, report.Missing.Count);
            Assert.True(report.MissingTruncated);
            Assert.Equal((1L, 1L), (report.Missing[0].From, report.Missing[0].To));
            Assert.Equal((3L, 3L), (report.Missing[1].From, report.Missing[1].To));

            var clean = await ReportAsync(repository, InvoiceRange, 2026);
            Assert.False(clean.MissingTruncated);
        });
    }

    /// <summary>
    ///     A type with two attributes numbered from one range, and a document that holds the same number in both: it is
    ///     one document, so the value is no duplicate; a value two documents hold is listed with each document once.
    /// </summary>
    [Fact]
    public async Task OneDocumentWithTheSameNumberInTwoAttributes_IsNoDuplicate()
    {
        await WithTenantAsync("gaptwoattr", async (repository, database) =>
        {
            var counter = await NewInvoiceRangeAsync(repository);
            counter.RtWellKnownName = LedgerRange;
            counter.Format = "LE-{counter:D5}";
            counter.PeriodKind = null;
            counter.ReferenceTimeZone = null;
            counter.CurrentValue = 2;
            await ApplyAsync(repository, Insert(counter));
            await SeedLedgerAsync(database, "LE-00001", "LE-00001");
            var two = new[]
            {
                await SeedLedgerAsync(database, "LE-00002", null), await SeedLedgerAsync(database, "LE-00002", null)
            };

            var report = await ReportAsync(repository, LedgerRange, null);

            var duplicate = Assert.Single(report.Duplicates);
            Assert.Equal(2, duplicate.SequenceValue);
            Assert.Equal(two.Select(s => s.ToString()).Order(StringComparer.Ordinal),
                duplicate.Documents.Select(d => d.RtId.ToString()).Order(StringComparer.Ordinal));
        });
    }

    /// <summary>
    ///     AB#10501 / AB#11221 (AC1): with the default deny of the default reader rule (a caller outside the reader set,
    ///     only the range itself readable) the report reads no document of the range's sources; without a filter it
    ///     reads all five.
    /// </summary>
    [Fact]
    public async Task DefaultReaderRule_DefaultDeny_ReportsNoDocument()
    {
        await WithTenantAsync("gapdeny", async (repository, database) =>
        {
            await InsertInvoiceRangeAsync(repository, database, (2027, 5));
            await SeedInvoicesAsync(database, Enumerable.Range(1, 5).Select(i => Number(2027, i)));

            var tenantId = database.DatabaseNamespace.DatabaseName;
            var dataSource = new MongoDbRepositoryDataSource(NullLogger<MongoDbRepositoryDataSource>.Instance,
                fixture.GetService<IAdminRepositoryAccess>().GetRepositoryClient(tenantId), tenantId, tenantId);
            // The caller may read the range itself (System/AutoIncrement allowed), so the report runs and only the
            // documents of the source type are denied.
            var counterType = fixture.GetService<ICkCacheService>()
                .GetRtCkType(tenantId, SystemCkIds.CkAutoIncrementTypeId.ToRtCkId()).CkTypeId.ToRtCkId()
                .SemanticVersionedFullName;
            var denySources = new Contracts.DataPermissions.RtDataSecurityQueryFilter([], [counterType], [],
                "client-roleless", [], DefaultDeny: true);

            async Task<NumberRangeGapReport?> RunAsync(Contracts.DataPermissions.RtDataSecurityQueryFilter? filter)
            {
                var query = new NumberRangeGapReportQuery(repository.TenantId,
                    fixture.GetService<ICkCacheService>(), dataSource, _ => Task.FromResult(filter));
                using var session = await repository.GetSessionAsync();
                return await query.RunAsync(session, InvoiceRange, 2027, TestContext.Current.CancellationToken);
            }

            var open = await RunAsync(null);
            Assert.NotNull(open);
            Assert.Equal(5, open.DocumentCount);

            var denied = await RunAsync(denySources);
            Assert.NotNull(denied);
            Assert.Equal(0, denied.DocumentCount);
        });
    }

    /// <summary>
    ///     The documents of many duplicate values are read in batches of <c>$in</c> (here 2 values per read, so five
    ///     values take three reads per source): every duplicate value is listed with both its documents.
    /// </summary>
    [Fact]
    public async Task DuplicateLookup_InBatches_ListsEveryDuplicate()
    {
        await WithTenantAsync("gapbatch", async (repository, database) =>
        {
            await InsertInvoiceRangeAsync(repository, database, (2027, 5));
            var numbers = Enumerable.Range(1, 5).Select(i => Number(2027, i)).ToList();
            await SeedInvoicesAsync(database, numbers.Concat(numbers));

            var tenantId = database.DatabaseNamespace.DatabaseName;
            var dataSource = new MongoDbRepositoryDataSource(NullLogger<MongoDbRepositoryDataSource>.Instance,
                fixture.GetService<IAdminRepositoryAccess>().GetRepositoryClient(tenantId), tenantId, tenantId);
            var query = new NumberRangeGapReportQuery(repository.TenantId, fixture.GetService<ICkCacheService>(),
                dataSource, _ => Task.FromResult<Contracts.DataPermissions.RtDataSecurityQueryFilter?>(null))
            {
                DuplicateLookupBatchSize = 2
            };
            using var session = await repository.GetSessionAsync();
            var report = await query.RunAsync(session, InvoiceRange, 2027, TestContext.Current.CancellationToken);

            Assert.NotNull(report);
            Assert.Equal([1L, 2L, 3L, 4L, 5L], report.Duplicates.Select(d => d.SequenceValue).Order());
            Assert.All(report.Duplicates, d => Assert.Equal(2, d.Documents.Count));
            Assert.Empty(report.Missing);
        });
    }

    private static IEnumerable<BsonDocument> Stages(BsonValue node)
    {
        switch (node)
        {
            case BsonDocument document:
                if (document.Contains("stage"))
                {
                    yield return document;
                }

                foreach (var element in document.Elements.Where(e => e.Name != "rejectedPlans"))
                {
                    foreach (var stage in Stages(element.Value))
                    {
                        yield return stage;
                    }
                }

                break;
            case BsonArray array:
                foreach (var stage in array.SelectMany(Stages))
                {
                    yield return stage;
                }

                break;
        }
    }

    private static async Task<NumberRangeRelease> ReleaseOfTheInvoiceRangeAsync(ITenantRepository repository)
    {
        var counter = await NewInvoiceRangeAsync(repository);
        Assert.True(NumberRangeRelease.TryCreate(counter, out var release, out var error), error);
        return release!;
    }

    private static string Number(int fiscalYear, long value) => $"RE-{fiscalYear:D4}-{value:D5}";

    /// <summary>The invoice range without periods (numbers of no fiscal year), with its counter at <paramref name="currentValue" />.</summary>
    private static async Task InsertPeriodFreeInvoiceRangeAsync(ITenantRepository repository, string format,
        int currentValue)
    {
        var counter = await NewInvoiceRangeAsync(repository);
        counter.Format = format;
        counter.PeriodKind = null;
        counter.ReferenceTimeZone = null;
        counter.CurrentValue = currentValue;
        await ApplyAsync(repository, Insert(counter));
    }

    private static async Task<NumberRangeGapReport> ReportAsync(ITenantRepository repository, string range,
        int? fiscalYear)
    {
        using var session = await repository.GetSessionAsync();
        var report = await repository.GetNumberRangeGapReportAsync(session, range, fiscalYear,
            TestContext.Current.CancellationToken);
        Assert.NotNull(report);
        return report;
    }

    /// <summary>The fiscal-year range of the invoices, with the given period counters.</summary>
    private static Task InsertInvoiceRangeAsync(ITenantRepository repository, IMongoDatabase database,
        params (int FiscalYear, long CurrentValue)[] periods) =>
        InsertInvoiceRangeAsync(repository, database, "RE-{yyyy}-{counter:D5}", periods);

    /// <summary>The fiscal-year range of the invoices with <paramref name="format" /> and the given period counters.</summary>
    private static async Task InsertInvoiceRangeAsync(ITenantRepository repository, IMongoDatabase database,
        string format, params (int FiscalYear, long CurrentValue)[] periods)
    {
        var counter = await NewInvoiceRangeAsync(repository);
        counter.Format = format;
        await ApplyAsync(repository, Insert(counter));

        if (periods.Length > 0)
        {
            // The counters of the seeded fiscal years, in the shape the allocator writes.
            var entries = new BsonArray(periods.Select(p => PeriodDocument(p.FiscalYear, p.CurrentValue)));
            var collection = database.GetCollection<BsonDocument>("RtEntity_SystemAutoIncrement");
            var result = await collection.UpdateOneAsync(new BsonDocument("_id", ObjectId.Parse(counter.RtId.ToString())),
                new BsonDocument("$set", new BsonDocument("attributes.periods", entries)),
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(1, result.ModifiedCount);
        }
    }

    private static async Task<RtAutoIncrement> NewInvoiceRangeAsync(ITenantRepository repository)
    {
        var counter = await repository.CreateTransientRtEntityAsync<RtAutoIncrement>();
        counter.RtId = OctoObjectId.GenerateNewId();
        counter.RtWellKnownName = InvoiceRange;
        counter.Format = "RE-{yyyy}-{counter:D5}";
        counter.CurrentValue = 0;
        counter.End = 99999;
        counter.PeriodKind = RtAutoIncrementPeriodKindsEnum.FiscalYear;
        counter.ReferenceTimeZone = Vienna;
        counter.Release = new RtNumberRangeReleaseRecord
        {
            StateAttribute = "DocumentState",
            ReleasedValues = new AttributeStringValueList(["Released", "Cancelled"])
        };
        return counter;
    }

    private static BsonDocument PeriodDocument(int fiscalYear, long currentValue)
    {
        var period = new RtAutoIncrementPeriodRecord();
        period.SetAttributeValue(nameof(RtAutoIncrementPeriodRecord.FiscalYear), AttributeValueTypesDto.Int, fiscalYear);
        period.SetAttributeValue(nameof(RtAutoIncrementPeriodRecord.CurrentValue), AttributeValueTypesDto.Int,
            currentValue);
        var document = new BsonDocument();
        using var writer = new BsonDocumentWriter(document);
        BsonSerializer.LookupSerializer<RtRecord>().Serialize(BsonSerializationContext.CreateRoot(writer), period);
        return document;
    }

    /// <summary>Stores an invoice straight into its collection, bypassing the allocator and the lock.</summary>
    private static async Task<OctoObjectId> SeedInvoiceAsync(IMongoDatabase database, string? number, int state)
    {
        var id = ObjectId.GenerateNewId();
        var attributes = new BsonDocument { ["title"] = "seeded", ["documentState"] = state };
        if (number != null)
        {
            attributes["number"] = number;
        }

        var now = DateTime.UtcNow;
        await database.GetCollection<BsonDocument>(InvoiceCollection).InsertOneAsync(new BsonDocument
        {
            ["_id"] = id, ["ckTypeId"] = InvoiceTypeId.SemanticVersionedFullName, ["rtCreationDateTime"] = now,
            ["rtChangedDateTime"] = now, ["attributes"] = attributes
        }, cancellationToken: TestContext.Current.CancellationToken);
        return new OctoObjectId(id.ToString());
    }

    /// <summary>Stores a released ledger document straight into its collection, bypassing the allocator.</summary>
    private static async Task<OctoObjectId> SeedLedgerAsync(IMongoDatabase database, string number,
        string? secondNumber)
    {
        var id = ObjectId.GenerateNewId();
        var attributes = new BsonDocument { ["title"] = "seeded", ["documentState"] = Released, ["number"] = number };
        if (secondNumber != null)
        {
            attributes["secondNumber"] = secondNumber;
        }

        var now = DateTime.UtcNow;
        await database.GetCollection<BsonDocument>(LedgerCollection).InsertOneAsync(new BsonDocument
        {
            ["_id"] = id, ["ckTypeId"] = LedgerTypeId.SemanticVersionedFullName, ["rtCreationDateTime"] = now,
            ["rtChangedDateTime"] = now, ["attributes"] = attributes
        }, cancellationToken: TestContext.Current.CancellationToken);
        return new OctoObjectId(id.ToString());
    }

    /// <summary>Stores released invoices with <paramref name="numbers" /> in one write, bypassing the allocator.</summary>
    private static async Task SeedInvoicesAsync(IMongoDatabase database, IEnumerable<string> numbers)
    {
        var now = DateTime.UtcNow;
        var documents = numbers.Select(number => new BsonDocument
        {
            ["_id"] = ObjectId.GenerateNewId(), ["ckTypeId"] = InvoiceTypeId.SemanticVersionedFullName,
            ["rtCreationDateTime"] = now, ["rtChangedDateTime"] = now,
            ["attributes"] = new BsonDocument { ["title"] = "seeded", ["documentState"] = Released, ["number"] = number }
        });
        await database.GetCollection<BsonDocument>(InvoiceCollection)
            .InsertManyAsync(documents, cancellationToken: TestContext.Current.CancellationToken);
    }

    private static IEntityUpdateInfo<RtEntity> Insert(RtEntity entity) => EntityUpdateInfo<RtEntity>.CreateInsert(entity);

    private static async Task ApplyAsync(ITenantRepository repository, params IEntityUpdateInfo<RtEntity>[] updates)
    {
        using var session = await repository.GetSessionAsync();
        session.StartTransaction();
        var operationResult = new OperationResult();
        await repository.ApplyChangesAsync(session, updates, operationResult);
        Assert.False(operationResult.HasErrors, operationResult.GetMessages());
        await session.CommitTransactionAsync();
    }

    private static RtEntity Invoice(int state) => new(InvoiceTypeId, OctoObjectId.GenerateNewId(),
        new Dictionary<string, object?> { ["Title"] = "invoice", ["DocumentState"] = state });

    private async Task WithTenantAsync(string prefix, Func<ITenantRepository, IMongoDatabase, Task> body)
    {
        var systemContext = fixture.GetSystemContext();
        var tenantId = $"{prefix}{Guid.NewGuid():N}"[..20];
        try
        {
            using (var session = await systemContext.GetAdminSessionAsync())
            {
                session.StartTransaction();
                await systemContext.CreateChildTenantAsync(session, tenantId, tenantId);
                await session.CommitTransactionAsync();
            }

            ITenantContext tenant;
            using (var session = await systemContext.GetAdminSessionAsync())
            {
                session.StartTransaction();
                tenant = await systemContext.GetChildTenantContextAsync(session, tenantId);
                await session.CommitTransactionAsync();
            }

            await tenant.ImportCkModelAsync(Model(SystemCkIds.CkModelId));
            await body(tenant.GetTenantRepository(), GetTenantDatabase(tenantId));
        }
        finally
        {
            await ThrowawayTenant.DropAsync(systemContext, tenantId);
        }
    }

    private IMongoDatabase GetTenantDatabase(string tenantId)
    {
        var config = fixture.GetService<IOptions<OctoSystemConfiguration>>().Value;
        var urlBuilder = new MongoUrlBuilder
        {
            Server = MongoServerAddress.Parse(config.DatabaseHost),
            Username = config.AdminUser,
            Password = config.AdminUserPassword,
            AuthenticationSource = config.AuthenticationDatabaseName,
            DatabaseName = config.AuthenticationDatabaseName,
            DirectConnection = config.UseDirectConnection
        };
        return new MongoClient(urlBuilder.ToMongoUrl()).GetDatabase(tenantId.ToLowerInvariant());
    }

    /// <summary>
    ///     Invoice (enum DocumentState, String Number from "GapInvoiceNumber", index on Number - the document model's
    ///     part, D12), Note (Int Number from "GapNoteNumber", index on Number) and Ledger (enum DocumentState, two String
    ///     attributes, Number and SecondNumber, from "GapLedgerNumber").
    /// </summary>
    private static CkCompiledModelRoot Model(CkModelId system)
    {
        var id = new CkModelId("GapReportTest-1.0.0");

        CkTypeIndexDto NumberIndex() => new()
        {
            IndexType = IndexTypeDto.Ascending, Fields = [new CkIndexFieldsDto { AttributePaths = ["Number"] }]
        };

        CkTypeAttributeDto Attribute(string attributeId, string name, string? reference = null) => new()
        {
            CkAttributeId = new CkId<CkAttributeId>(id, new CkAttributeId(attributeId)), AttributeName = name,
            IsOptional = true, AutoIncrementReference = reference
        };

        CkCompiledTypeDto Type(string typeName, params CkTypeAttributeDto[] attributes) => new()
        {
            TypeId = new CkTypeId($"{typeName}-1"), IsCollectionRoot = true,
            DerivedFromCkTypeId = new CkId<CkTypeId>(system, new CkTypeId("Entity-1")),
            Attributes = [Attribute("Title-1", "Title"), .. attributes],
            Indexes = [NumberIndex()]
        };

        return new CkCompiledModelRoot
        {
            ModelId = id,
            Description = "Gap report of number ranges",
            Dependencies = [system],
            Attributes =
            [
                new CkAttributeDto { AttributeId = new CkAttributeId("Title-1"), ValueType = AttributeValueTypesDto.String },
                new CkAttributeDto
                {
                    AttributeId = new CkAttributeId("DocumentState-1"), ValueType = AttributeValueTypesDto.Enum,
                    ValueCkEnumId = new CkId<CkEnumId>(id, new CkEnumId("DocumentStates-1"))
                },
                new CkAttributeDto
                    { AttributeId = new CkAttributeId("InvoiceNumber-1"), ValueType = AttributeValueTypesDto.String },
                new CkAttributeDto
                    { AttributeId = new CkAttributeId("NoteNumber-1"), ValueType = AttributeValueTypesDto.Int },
                new CkAttributeDto
                    { AttributeId = new CkAttributeId("SecondNumber-1"), ValueType = AttributeValueTypesDto.String }
            ],
            Enums =
            [
                new CkEnumDto
                {
                    EnumId = new CkEnumId("DocumentStates-1"),
                    Values =
                    [
                        new CkEnumValueDto { Key = 0, Name = "Draft" },
                        new CkEnumValueDto { Key = 1, Name = "Released" },
                        new CkEnumValueDto { Key = 2, Name = "Cancelled" }
                    ]
                }
            ],
            Types =
            [
                Type("Invoice", Attribute("DocumentState-1", "DocumentState"),
                    Attribute("InvoiceNumber-1", "Number", InvoiceRange)),
                Type("Note", Attribute("NoteNumber-1", "Number", NoteRange)),
                Type("Ledger", Attribute("DocumentState-1", "DocumentState"),
                    Attribute("InvoiceNumber-1", "Number", LedgerRange),
                    Attribute("SecondNumber-1", "SecondNumber", LedgerRange))
            ]
        };
    }
}
