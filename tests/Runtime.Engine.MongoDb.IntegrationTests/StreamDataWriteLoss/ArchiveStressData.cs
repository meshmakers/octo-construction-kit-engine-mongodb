using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.StreamData;
using Meshmakers.Octo.Runtime.Engine.CrateDb;
using Meshmakers.Octo.Runtime.Engine.CrateDb.Client;
using Meshmakers.Octo.Runtime.Engine.CrateDb.Dtos;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.StreamDataWriteLoss;

/// <summary>
///     The archive table, rows and query breaker limits the archive memory-pressure tests write with.
/// </summary>
internal static class ArchiveStressData
{
    /// <summary>
    ///     Rows of one stress write: three full multi-row statements, each split by CrateDB into one shard request per
    ///     shard of about 400 rows of about 2 KB.
    /// </summary>
    public const int RowsPerWriter = 2500;

    /// <summary>
    ///     Query breaker limit of the archive stress writes: 256 KiB, about a quarter of one shard request of a
    ///     <see cref="RowsPerWriter" /> write. CrateDB (6.4.6, <c>TransportShardAction</c>) accounts every shard request
    ///     of an insert against the query breaker while it runs ("upsert request"). Above the size of one request the
    ///     breaker trips only while several requests run at the same time, which depends on timing: the former limits
    ///     (8 MiB unguarded, 128 MB guarded) tripped on a slow machine and never on the fast CI agent (Performance run
    ///     166277: 0 trips in 8 rounds). Below it every shard request trips on its own, also the one of a lone writer.
    /// </summary>
    public const string BreakerLimitBelowOneShardRequest = "256kb";

    public static readonly RtCkId<CkTypeId> Type = new("Test", new CkTypeId("Meter"));
    public static readonly DateTime Origin = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);

    public static readonly ArchiveConflictKey[] Precedence =
    [
        new(ArchiveConflictKey.OriginKey, ConflictKeyOrder.HigherWins),
        new("dataquality", ConflictKeyOrder.LowerWins)
    ];

    public static readonly ArchiveColumnDdl[] Columns =
    [
        new("Value", new CrateColumnType.Primitive("DOUBLE PRECISION"), false, false),
        new("DataQuality", new CrateColumnType.Primitive("INTEGER"), false, false),
        new("Note", new CrateColumnType.Primitive("TEXT"), false, false)
    ];

    public static readonly string[] UserColumns = ["value", "dataquality", "note"];

    private static readonly OctoObjectId Meter = new("65f000000000000000000001");

    private static readonly string Note = new('x', 2000);

    public static string CreateTableDdl(string table, bool guarded)
        => guarded
            ? ArchiveDdlGenerator.GenerateCreateWindowedTable(table, Columns, 2, 0)
            : ArchiveDdlGenerator.GenerateCreateTable(table, Columns, 2, 0);

    /// <summary>
    ///     Builds the data points now and returns the write that sends them, so that nothing but the write itself runs
    ///     when it is called.
    /// </summary>
    public static Func<Task<IReadOnlyList<SkippedArchiveRow>>> PrepareWrite(CrateDatabaseClient client, string table,
        IEnumerable<Row> rows, string tenant, bool guarded)
    {
        if (guarded)
        {
            var timeRangePoints = rows.Select(row => row.ToTimeRange()).ToList();
            return () => client.InsertTimeRangeDataAsync(tenant, table, UserColumns, timeRangePoints,
                conflictPrecedence: Precedence);
        }

        var rawPoints = rows.Select(row => row.ToRaw()).ToList();
        return () => client.InsertDataAsync(tenant, table, UserColumns, rawPoints);
    }

    public sealed record Row(int Index, double Value, int Quality)
    {
        private Dictionary<string, object?> Attributes() => new()
        {
            ["value"] = Value, ["dataquality"] = Quality, ["note"] = Note
        };

        public TimeRangeDataPointDto ToTimeRange() => new(Attributes())
        {
            RtId = Meter,
            CkTypeId = Type,
            From = Origin.AddMinutes(15 * Index),
            To = Origin.AddMinutes(15 * (Index + 1))
        };

        public DataPointDto ToRaw() => new(Attributes())
        {
            RtId = Meter,
            CkTypeId = Type,
            Timestamp = Origin.AddMinutes(15 * Index)
        };
    }
}
