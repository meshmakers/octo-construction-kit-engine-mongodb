using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Engine.Versioning;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSystemModelCheck;

/// <summary>
///     The <c>minEngineVersion</c> of a compiled model is stamped by the compiler from the closure it resolved:
///     the highest of the model's own requirement and the <c>minEngineVersion</c> of every resolved dependency
///     (<c>CatalogModelResolver</c>). The catalog keeps the stamp of the first publish (System.UI-2.12.0 compiled against
///     System-2.8.0: 3.5.1), a service built later embeds the same model version compiled against System-2.11.0, whose
///     write restrictions need 3.5.71, and the tenant rows carry that stamp. The engine's publish gate ignores the stamp
///     (<c>CkPublishEquivalence.NormalizeCompilerStampedMetadata</c>); the restore check validates it instead of comparing
///     it exactly.
///     <para>
///         A restored stamp that differs from the catalog's, or any stamp next to a moved closure, is genuine only
///         when it is exactly the value the compiler writes for the restored closure, <c>Max(published stamp, stamp of every restored closure entry as the catalog
///         publishes it, or its derived requirement when it carries none)</c>, and the running engine satisfies it. The
///         published stamp is the floor because it already holds the model's own requirement; a model the catalog
///         publishes without a stamp counts with its own derived requirement instead. A stamp above that value
///         (fabricated), below it, removed or unparsable (an older engine would load a model whose dependencies need a
///         newer one) is another content.
///     </para>
/// </summary>
internal static class RestoreSystemModelEngineStamp
{
    /// <summary>
    ///     True when the stamp of a compared model must be validated with <see cref="IsGenuine" />: the stamp differs from
    ///     the catalog's, or the closure moved - a moved closure can raise the compiler's stamp, so keeping the catalog's
    ///     stamp next to it is not genuine either (a stamp below the compiler's). Identical content and a closure that
    ///     names the same versions need no validation.
    /// </summary>
    internal static bool IsValidationRequired(RestoreSystemModelContentComparison comparison) =>
        comparison.Match == RestoreSystemModelContentMatch.CompilerStamped &&
        (comparison.MinEngineVersionRestamped || comparison.MovedClosureEntries.Count > 0);

    /// <summary>
    ///     The stamp the compiler writes for <paramref name="published" /> when it resolves the closure
    ///     <paramref name="closureAsPublished" /> (the catalog's models of the restored closure entries); null when none of
    ///     them requires an engine version. A model published without a stamp counts with its own derived requirement,
    ///     like every closure entry without one, so its own requirement is never left out of the floor.
    /// </summary>
    internal static string? Expected(CkCompiledModelRoot published,
        IEnumerable<CkCompiledModelRoot> closureAsPublished) =>
        CkEngineVersion.Max(closureAsPublished
            .Select(d => d.MinEngineVersion ?? CkEngineVersion.GetRequiredMinEngineVersion(d))
            .Prepend(published.MinEngineVersion ?? CkEngineVersion.GetRequiredMinEngineVersion(published)));

    /// <summary>
    ///     True when the <c>minEngineVersion</c> of <paramref name="restored" /> is the stamp the compiler writes for its
    ///     closure (<see cref="Expected" />) and <paramref name="runningEngine" /> satisfies it. Fails closed: every entry
    ///     of the restored closure must be in <paramref name="closureAsPublished" />, the stamp must be set and parsable,
    ///     and every published stamp it is computed from must be parsable.
    /// </summary>
    /// <param name="restored">The model read back from the restored database.</param>
    /// <param name="published">The catalog's model of the same id.</param>
    /// <param name="closureAsPublished">The catalog's model of every entry of the restored closure.</param>
    /// <param name="runningEngine">The running engine's version (<see cref="CkEngineVersion.Current" />).</param>
    internal static bool IsGenuine(CkCompiledModelRoot restored, CkCompiledModelRoot published,
        IReadOnlyCollection<CkCompiledModelRoot> closureAsPublished, Version? runningEngine)
    {
        var closure = restored.Dependencies ?? [];
        if (closure.Any(entry => closureAsPublished.All(d => !Equals(d.ModelId, entry))) ||
            closureAsPublished.Any(d => closure.All(entry => !Equals(d.ModelId, entry))))
        {
            return false;
        }

        var stamp = restored.MinEngineVersion;
        if (stamp == null || !Version.TryParse(stamp, out _))
        {
            return false;
        }

        // CkEngineVersion.Max skips values it cannot parse; a published or closure stamp it cannot parse leaves the
        // expected value unknown, so the stamp cannot be verified.
        if (closureAsPublished.Select(d => d.MinEngineVersion).Prepend(published.MinEngineVersion)
            .Any(v => v != null && !Version.TryParse(v, out _)))
        {
            return false;
        }

        return string.Equals(stamp, Expected(published, closureAsPublished), StringComparison.Ordinal) &&
               CkEngineVersion.IsSatisfiedBy(stamp, runningEngine);
    }
}
