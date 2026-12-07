using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Services.RestoreSystemModelCheck;

/// <summary>How the content of a restored model compares with the catalog's model of the same id.</summary>
internal enum RestoreSystemModelContentMatch
{
    /// <summary>Canonical content identical, the resolved dependency closure included.</summary>
    Identical,

    /// <summary>
    ///     Identical except the compiler-stamped members: the resolved dependency closure of a range-retaining model, whose
    ///     entries moved within the declared ranges (<see cref="RestoreSystemModelClosure" />), and/or the
    ///     <c>minEngineVersion</c>. Genuine once every moved entry names a published version and, when the stamp was
    ///     restamped or the closure moved (<see cref="RestoreSystemModelEngineStamp.IsValidationRequired" />), the stamp is
    ///     the one the compiler writes for the restored closure (<see cref="RestoreSystemModelEngineStamp" />).
    /// </summary>
    CompilerStamped,

    /// <summary>Another content: a manipulated model.</summary>
    Differs
}

/// <summary>The comparison of a restored model with the catalog's model of the same id.</summary>
/// <param name="Match">How the two compare.</param>
/// <param name="MovedClosureEntries">
///     With <see cref="RestoreSystemModelContentMatch.CompilerStamped" />: the closure entries of the restored model that
///     differ from the catalog's; each must name a published version. Empty otherwise.
/// </param>
/// <param name="MinEngineVersionRestamped">
///     With <see cref="RestoreSystemModelContentMatch.CompilerStamped" />: the restored <c>minEngineVersion</c> differs
///     from the catalog's; the caller must validate it with <see cref="RestoreSystemModelEngineStamp" />. False otherwise.
/// </param>
internal sealed record RestoreSystemModelContentComparison(
    RestoreSystemModelContentMatch Match,
    IReadOnlyList<CkModelId> MovedClosureEntries,
    bool MinEngineVersionRestamped = false)
{
    /// <summary>
    ///     True unless the content differs. With <see cref="RestoreSystemModelContentMatch.CompilerStamped" /> the caller
    ///     still checks the moved entries and the stamp before the content counts as genuine.
    /// </summary>
    public bool IsGenuineContent => Match != RestoreSystemModelContentMatch.Differs;
}

/// <summary>
///     AB#10061: the resolved dependency closure (<c>dependencies</c>) of a range-retaining compiled model is written by
///     the compiler from whatever dependency versions the build saw: the catalog keeps the closure of the first publish
///     (System.UI-2.12.0 lists System-2.8.0), a service built later embeds the same model version with System-2.10.0, and
///     the tenant rows carry the closure of the service that imported them. For such a model the closure decides nothing
///     at run time: references are major-qualified and bound when the model loads, the declared ranges and floors
///     (<c>dependencyRanges</c>) decide what resolves. The engine's publish gate treats such a closure move as no change
///     of the model (<c>CkClosureMove</c>, AB#5435); the restore check follows the same rule and validates the closure
///     on its own instead of comparing it exactly.
///     <para>
///         The closure of the restored model is accepted when all of this holds, otherwise the model counts as another
///         content: both models are range-retaining (their declared ranges are compared exactly with the rest of the
///         model); the closure names exactly the same models as the catalog's, each once; every entry that differs is a
///         concrete version of the same major as the catalog's entry and, when the model declares a range for that name,
///         inside the effective range (range with its floor). The caller additionally requires every moved entry to be a
///         published version (reason <c>dependency_unpublished</c>). That accepts a superset of what a build can write (an
///         entry may also move down; an entry without a declared range, a transitive one, may move anywhere inside its
///         major); it is safe because the closure of a range-retaining model has no effect at run time (resolution and
///         requirements use the ranges, the model graph only the names, the upgrade guard no pin of a range-retaining
///         dependent, the surface check a pin only for a name without a declared range). Classic models (no
///         <c>dependencyRanges</c>) resolve by their exact pins: their closure is compared exactly. The
///         <c>minEngineVersion</c> the compiler stamps from the closure is left out of the exact comparison as well and
///         validated by the caller (<see cref="RestoreSystemModelEngineStamp" />).
///     </para>
/// </summary>
internal static class RestoreSystemModelClosure
{
    /// <summary>Compares <paramref name="readBack" /> (a tenant's model) with <paramref name="published" /> (the catalog's).</summary>
    internal static RestoreSystemModelContentComparison Compare(CkCompiledModelRoot readBack,
        CkCompiledModelRoot published)
    {
        if (string.Equals(CkCompiledModelCanonicalizer.ToCanonicalJson(readBack),
                CkCompiledModelCanonicalizer.ToCanonicalJson(published), StringComparison.Ordinal))
        {
            return new RestoreSystemModelContentComparison(RestoreSystemModelContentMatch.Identical, []);
        }

        // The minEngineVersion is stamped by the compiler from the closure it resolved; it is left out of the
        // exact comparison here and validated by the caller (RestoreSystemModelEngineStamp).
        var restamped = !string.Equals(readBack.MinEngineVersion, published.MinEngineVersion, StringComparison.Ordinal);
        if (restamped && string.Equals(CkCompiledModelCanonicalizer.ToCanonicalJson(readBack, false, true),
                CkCompiledModelCanonicalizer.ToCanonicalJson(published, false, true), StringComparison.Ordinal))
        {
            return new RestoreSystemModelContentComparison(RestoreSystemModelContentMatch.CompilerStamped, [], true);
        }

        var moved = MovedWithinDeclaredRanges(readBack, published);
        if (moved == null || !string.Equals(CkCompiledModelCanonicalizer.ToCanonicalJson(readBack, true, true),
                CkCompiledModelCanonicalizer.ToCanonicalJson(published, true, true), StringComparison.Ordinal))
        {
            return new RestoreSystemModelContentComparison(RestoreSystemModelContentMatch.Differs, []);
        }

        return new RestoreSystemModelContentComparison(RestoreSystemModelContentMatch.CompilerStamped, moved,
            restamped);
    }

    /// <summary>
    ///     The closure entries of <paramref name="readBack" /> that moved within the declared ranges of
    ///     <paramref name="published" />, or null when the closures differ in any other way (see the type remarks). An
    ///     empty list means the closures name the same versions (in another order or form).
    /// </summary>
    internal static IReadOnlyList<CkModelId>? MovedWithinDeclaredRanges(CkCompiledModelRoot readBack,
        CkCompiledModelRoot published)
    {
        if (!readBack.IsRangeRetaining || !published.IsRangeRetaining)
        {
            return null;
        }

        var restored = ByName(readBack.Dependencies);
        var catalog = ByName(published.Dependencies);
        if (restored == null || catalog == null || restored.Count != catalog.Count ||
            restored.Keys.Any(name => !catalog.ContainsKey(name)))
        {
            return null;
        }

        var moved = new List<CkModelId>();
        foreach (var (name, entry) in restored)
        {
            var publishedEntry = catalog[name];
            if (entry.Equals(publishedEntry))
            {
                continue;
            }

            if (entry.IsMajorQualified || publishedEntry.IsMajorQualified ||
                entry.Version.Major != publishedEntry.Version.Major)
            {
                return null;
            }

            var declared = published.DependencyRanges!.FirstOrDefault(d =>
                string.Equals(d.Range.Name, name, StringComparison.Ordinal));
            if (declared != null && !declared.IsSatisfiedBy(entry))
            {
                return null;
            }

            moved.Add(entry);
        }

        return moved;
    }

    /// <summary>The closure by model name; null when a name occurs twice.</summary>
    private static Dictionary<string, CkModelId>? ByName(IReadOnlyCollection<CkModelId>? closure)
    {
        var result = new Dictionary<string, CkModelId>(StringComparer.Ordinal);
        foreach (var entry in closure ?? [])
        {
            if (!result.TryAdd(entry.Name, entry))
            {
                return null;
            }
        }

        return result;
    }
}
