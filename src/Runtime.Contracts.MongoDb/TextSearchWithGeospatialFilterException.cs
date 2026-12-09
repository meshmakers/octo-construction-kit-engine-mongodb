namespace Meshmakers.Octo.Runtime.Contracts.MongoDb;

/// <summary>
///     Thrown when a runtime-entity query by CK type combines a text search with a geospatial (near) filter. MongoDB
///     accepts a text search and a <c>$geoNear</c> each only as the first stage of a pipeline, so the two cannot run in
///     one query; the query is refused before anything is read instead of ignoring one of them.
/// </summary>
/// <remarks><see cref="Exception.Message" /> starts with <see cref="Code" /> and names the CK type.</remarks>
public sealed class TextSearchWithGeospatialFilterException : OperationFailedException
{
    /// <summary>The stable error code of the refusal.</summary>
    public const string RefusalCode = "RT_TEXT_SEARCH_WITH_GEOSPATIAL_FILTER";

    private TextSearchWithGeospatialFilterException(string ckTypeId, string message) : base(message)
    {
        CkTypeId = ckTypeId;
    }

    /// <summary>The stable error code, <see cref="RefusalCode" />.</summary>
    public string Code => RefusalCode;

    /// <summary>The CK type the refused query read.</summary>
    public string CkTypeId { get; }

    /// <summary>Builds the refusal for a query on <paramref name="ckTypeId" />.</summary>
    /// <param name="ckTypeId">The CK type the refused query read.</param>
    public static TextSearchWithGeospatialFilterException Create(string ckTypeId)
    {
        var message =
            $"{RefusalCode}: the query on CK type '{ckTypeId}' combines a text search with a geospatial filter. " +
            "MongoDB runs each of them only as the first stage of a query, so they cannot be combined. Use one of " +
            "them, or an attribute search together with the geospatial filter.";
        return new TextSearchWithGeospatialFilterException(ckTypeId, message);
    }
}
