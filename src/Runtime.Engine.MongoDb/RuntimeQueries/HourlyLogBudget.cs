namespace Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;

/// <summary>
///     AB#11348: lets each key log once per interval and at most <c>capacity</c> lines per interval in total, so the
///     number of log lines of a process does not grow with its pipelines. Thread-safe.
/// </summary>
internal sealed class HourlyLogBudget(int capacity, TimeSpan interval)
{
    /// <summary>What to do with one line.</summary>
    internal enum Verdict
    {
        /// <summary>Log it.</summary>
        Log,

        /// <summary>Leave it out: the key was logged in this interval, or the budget is used up.</summary>
        Skip,

        /// <summary>Leave it out: the first line the used-up budget suppresses in this interval; say so once.</summary>
        ExhaustedFirst
    }

    private readonly object _lock = new();
    private readonly Dictionary<(string Tenant, string Key), DateTimeOffset> _logged = new();

    // Every logged line in order, kept when a tenant is forgotten: forgetting a tenant must not refill the budget.
    private readonly Queue<DateTimeOffset> _lines = new();
    private DateTimeOffset? _exhaustionReported;

    public Verdict Check(string tenantId, string key, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (_logged.TryGetValue((tenantId, key), out var last) && now - last < interval)
            {
                return Verdict.Skip;
            }

            while (_lines.TryPeek(out var oldest) && now - oldest >= interval)
            {
                _lines.Dequeue();
            }

            if (_lines.Count >= capacity)
            {
                if (_exhaustionReported is { } reported && now - reported < interval)
                {
                    return Verdict.Skip;
                }

                _exhaustionReported = now;
                return Verdict.ExhaustedFirst;
            }

            if (_logged.Count >= capacity)
            {
                // Fewer than capacity keys are active here, so at least one expired key is removed.
                foreach (var (expired, at) in _logged)
                {
                    if (now - at >= interval)
                    {
                        _logged.Remove(expired);
                    }
                }
            }

            _logged[(tenantId, key)] = now;
            _lines.Enqueue(now);
            return Verdict.Log;
        }
    }

    public void ForgetTenant(string tenantId)
    {
        lock (_lock)
        {
            foreach (var key in _logged.Keys)
            {
                if (string.Equals(key.Tenant, tenantId, StringComparison.OrdinalIgnoreCase))
                {
                    _logged.Remove(key);
                }
            }
        }
    }
}
