using System.Text.RegularExpressions;

namespace Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;

public class OctoSystemConfiguration()
{
    private string _systemDatabaseName = "OctoSystem";
    private string _systemTenantId = "OctoSystem";

    public OctoSystemConfiguration(string databaseHost)
        : this()
    {
        DatabaseHost = databaseHost;
    }

    public string DatabaseHost { get; set; } = "localhost:27017";

    public string SystemTenantId
    {
        get => _systemTenantId;
        set
        {
            if (value == null || !Regex.IsMatch(value, ContractConstants.RegexWithoutWhitespaces))
            {
                throw ConfigurationErrorException.InvalidConfigurationValue("SystemTenantId", value);
            }

            _systemTenantId = value;
        }
    }

    public string SystemDatabaseName
    {
        get => _systemDatabaseName;
        set
        {
            if (value == null || !Regex.IsMatch(value, ContractConstants.RegexWithoutWhitespaces))
            {
                throw ConfigurationErrorException.InvalidConfigurationValue("SystemDatabaseName", value);
            }

            _systemDatabaseName = value;
        }
    }

    private string _tenantDatabasePrefix = string.Empty;

    /// <summary>
    /// Optional tenant-database prefix of this instance (AB#8797, Epic AB#4944). When set, a tenant created without
    /// an explicit database name gets the database <c>&lt;prefix&gt;&lt;tenantId&gt;</c>, and a create or attach
    /// with an explicit name that does not start with the prefix is refused with the generic "not available"
    /// conflict. Two instances on one MongoDB server (different <see cref="SystemDatabaseName" />s) with different
    /// prefixes can then create tenants with the same id. DEFAULT EMPTY: no prefix, every name exactly as before.
    /// Tenants registered before a prefix was set keep their database names and keep working (no rename).
    /// The MongoDB counterpart of <c>StreamData:SchemaInstancePrefix</c> (CrateDB); deliberately its own setting,
    /// because existing instances may set one without the other. Environment variable
    /// <c>OCTO_SYSTEM__TENANTDATABASEPREFIX</c>. Normalized to lower case; at most
    /// <see cref="TenantDatabaseNames.MaxPrefixBytes" /> ASCII letters, digits, '-' and '_'. Anything else fails when
    /// the configuration is bound, naming this option.
    /// </summary>
    public string TenantDatabasePrefix
    {
        get => _tenantDatabasePrefix;
        set
        {
            var normalized = TenantDatabaseNames.NormalizePrefix(value);
            var reason = TenantDatabaseNames.ValidatePrefix(normalized);
            if (reason != null)
            {
                throw ConfigurationErrorException.InvalidConfigurationValue(nameof(TenantDatabasePrefix), value,
                    reason);
            }

            _tenantDatabasePrefix = normalized;
        }
    }

    public string DatabaseUser { get; set; } = "octo-system-ds-user-{0}";
    public string? DatabaseUserPassword { get; set; }
    public string AdminUser { get; set; } = "octo-system-admin";
    public string? AdminUserPassword { get; set; }

    public string AuthenticationDatabaseName { get; set; } = "admin";

    /// <summary>Lowest accepted <see cref="MongoRestoreBatchSize"/>.</summary>
    public const int MinMongoRestoreBatchSize = 1;

    /// <summary>Highest accepted <see cref="MongoRestoreBatchSize"/> (the tool's own default is 1000).</summary>
    public const int MaxMongoRestoreBatchSize = 1000;

    /// <summary>Default of <see cref="MongoRestoreBatchSize"/>.</summary>
    public const int DefaultMongoRestoreBatchSize = 100;

    private int _mongoRestoreBatchSize = DefaultMongoRestoreBatchSize;

    /// <summary>
    /// Documents per bulk insert of <c>mongorestore --batchSize</c> (AB#6981). Environment variable
    /// <c>OCTO_System__MongoRestoreBatchSize</c>. Default 100, valid 1..1000; anything else fails when the
    /// configuration is bound, naming this option.
    /// </summary>
    /// <remarks>
    /// The server accepts a message of at most 48,000,000 bytes (<c>maxMessageSizeBytes</c>) and a document of at most
    /// 16 MiB (<c>maxBsonObjectSize</c>). The tool flushes a batch when the count reaches the batch size or the bytes reach
    /// 48 MB, but it checks the bytes only after it added a document, so a batch that is just below the limit plus one
    /// more document plus the message envelope is over it (mongo-tools TOOLS-4142, TOOLS-4145, TOOLS-2875). With the
    /// tool's default of 1000 documents that happens once the average document is above about 48 KB: restoring
    /// 864,070 documents of 73 KB failed with <c>msgLen 48000084 &gt; 48000000</c>. A count of 100 keeps a batch at
    /// 100 x average, i.e. below the byte limit for typical documents (averages up to about 480 KB), so the byte rule is
    /// rarely what ends a batch and the overshoot becomes unlikely. It is not a guarantee: the count bounds the number of
    /// documents, not their total size, so a batch of a few documents near the 16 MiB limit can still exceed the message
    /// limit. The cost is more round trips for small documents. Raise it for collections of tiny documents, lower it when
    /// the average document is above 480 KB or the collection holds very large documents. The figures were measured with
    /// mongorestore 100.16.0; check the version a deployment ships before relying on them.
    /// </remarks>
    public int MongoRestoreBatchSize
    {
        get => _mongoRestoreBatchSize;
        set
        {
            if (value < MinMongoRestoreBatchSize || value > MaxMongoRestoreBatchSize)
            {
                throw ConfigurationErrorException.OutOfRangeConfigurationValue(nameof(MongoRestoreBatchSize), value,
                    MinMongoRestoreBatchSize, MaxMongoRestoreBatchSize);
            }

            _mongoRestoreBatchSize = value;
        }
    }

    /// <summary>Lowest accepted <see cref="HeartbeatIntervalMs"/>: the MongoDB driver's minimum heartbeat interval.</summary>
    public const int MinHeartbeatIntervalMs = 500;

    /// <summary>Highest accepted <see cref="HeartbeatIntervalMs"/> (one hour).</summary>
    public const int MaxHeartbeatIntervalMs = 3_600_000;

    private int? _heartbeatIntervalMs;

    /// <summary>
    /// Optional interval in milliseconds between the server monitoring heartbeats of the MongoDB driver (AB#9629).
    /// DEFAULT NULL: the driver's own default (10 s) applies, exactly as before. Environment variable
    /// <c>OCTO_System__HeartbeatIntervalMs</c>; valid 500..3,600,000, anything else fails when the configuration is
    /// bound, naming this option.
    /// </summary>
    /// <remarks>
    /// Test hosts set the minimum (500 ms): the driver arms the next heartbeat delay as a timer that is not cancelled
    /// when the client is disposed, and that timer keeps the execution context it was created in (and everything
    /// reachable from it, e.g. a disposed test host) alive until it fires. A short interval bounds that time.
    /// A production host has no reason to set it; a shorter interval means more monitoring traffic.
    /// </remarks>
    public int? HeartbeatIntervalMs
    {
        get => _heartbeatIntervalMs;
        set
        {
            if (value is { } ms && (ms < MinHeartbeatIntervalMs || ms > MaxHeartbeatIntervalMs))
            {
                throw ConfigurationErrorException.OutOfRangeConfigurationValue(nameof(HeartbeatIntervalMs), ms,
                    MinHeartbeatIntervalMs, MaxHeartbeatIntervalMs);
            }

            _heartbeatIntervalMs = value;
        }
    }

    public bool UseTls { get; set; } = false;

    public bool AllowInsecureTls { get; set; } = true;
    
    /// <summary>
    /// When set to true, the MongoDB connection will be established directly to the database host, without using the other nodes in the replica set.
    /// </summary>
    public bool UseDirectConnection { get; set; } = false;

    /// <summary>
    /// The name of the MongoDB replica set. When set, the driver explicitly connects to the named replica set,
    /// which is required for multi-document transactions to work correctly with MongoDB.Driver v3.x.
    /// </summary>
    public string? ReplicaSetName { get; set; }

    /// <summary>
    /// Threshold in milliseconds above which a MongoDB command is logged at WARN level and tagged as slow.
    /// Set to 0 to disable slow-query logging entirely (OpenTelemetry histograms are still emitted).
    /// </summary>
    public int SlowQueryThresholdMs { get; set; } = 100;

    /// <summary>
    /// AB#9138: from this skip on, a sorted page of a runtime-entity type query is hinted to the index that provides
    /// its sort (when there is one). A deep page otherwise spends its time in MongoDB's plan trial, which cannot end
    /// early once the skipped documents exceed what one trial produces. Shallow pages keep the planner's choice: a
    /// selective filter is often answered faster by its own index plus a small sort than by a walk along the sort
    /// index. 0 hints every sorted page, a negative value never hints. Env var
    /// <c>OCTO_System__PagingIndexHintMinSkip</c>.
    /// </summary>
    public int PagingIndexHintMinSkip { get; set; } = 1000;

    /// <summary>
    /// AB#9138: when the filter of a deep sorted page has an index of its own, the page is hinted to the sort index only
    /// when at least this many entities match (exact count when the caller asked for the total, otherwise a count
    /// capped at this value). With fewer matches the planner answers faster through the filter's index and a small sort
    /// (measured 20-32 ms against 405-406 ms with the hint over 900,000 entities). 0 or less hints such a page without
    /// counting. Env var <c>OCTO_System__PagingIndexHintMinMatches</c>.
    /// </summary>
    public int PagingIndexHintMinMatches { get; set; } = 50_000;

    /// <summary>
    /// Threshold in milliseconds above which the truncated BSON command body is included in the slow-query
    /// WARN log line. Must be greater than or equal to <see cref="SlowQueryThresholdMs"/>; values below
    /// the slow-query threshold are ignored. Set to 0 to disable full-command logging.
    /// </summary>
    public int SlowQueryFullCommandLogMs { get; set; } = 1000;

    /// <summary>
    /// Maximum length in bytes of the BSON command preview attached to slow-query log entries.
    /// Prevents huge aggregation pipelines from flooding the log.
    /// </summary>
    public int SlowQueryCommandPreviewBytes { get; set; } = 2048;

    /// <summary>
    /// Number of slow-query entries the per-service in-memory ring buffer retains for the
    /// Refinery Studio Diagnostics surface. Default 1000, set to 0 to disable buffer capture
    /// (metrics and slow-log still fire). At ~3 KB per entry the default is ~3 MB resident.
    /// </summary>
    public int SlowQueryBufferSize { get; set; } = 1000;

    /// <summary>
    /// Master switch for the asynchronous <c>explain()</c> capture of slow queries (Stage 2B
    /// Performance Advisor). When <c>false</c>, no explain probe is ever scheduled and the
    /// cache stays empty. Existing slow-query metrics / log / buffer behaviour is unaffected.
    /// </summary>
    public bool SlowQueryExplainEnabled { get; set; } = true;

    /// <summary>
    /// Minimum seconds between explain captures for the same
    /// <c>(Fingerprint, CommandName, Target, Database)</c> key. Within this window a slow
    /// query that already has a cached explain does not trigger a new round-trip. Default 300 s.
    /// </summary>
    public int SlowQueryExplainCooldownSeconds { get; set; } = 300;

    /// <summary>
    /// Maximum distinct keys held in the explain cache. On overflow the oldest entry is
    /// FIFO-evicted (Interlocked counter, same pattern as <c>SlowQueriesBuffer</c>).
    /// Default 5000; at ~5 KB per stored preview that bounds resident memory at ~25 MB.
    /// </summary>
    public int SlowQueryExplainCacheCapacity { get; set; } = 5000;

    /// <summary>
    /// Per-explain wall-clock budget in seconds. The MongoDB driver call gets a
    /// CancellationToken derived from this; on timeout the cache records
    /// <c>Status=failed</c> with <c>ErrorMessage=&quot;timeout&quot;</c>. Default 5 s.
    /// </summary>
    public int SlowQueryExplainTimeoutSeconds { get; set; } = 5;

    /// <summary>
    /// UTF-8 byte cap on the truncated raw <c>queryPlanner</c> JSON stored on each
    /// <c>SlowQueryExplain</c>. Default 4096; matches the order-of-magnitude of
    /// <c>SlowQueryCommandPreviewBytes</c> so neither half of the entry dominates.
    /// </summary>
    public int SlowQueryExplainPreviewBytes { get; set; } = 4096;
}