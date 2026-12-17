namespace Meshmakers.Octo.Runtime.Contracts.MongoDb;

/// <summary>
///     The caller may not read the type a request needs in full (AB#10501): a data policy or the default reader rule
///     denies it rows of that type, and the request cannot filter them row by row (a change-stream subscription).
/// </summary>
[Serializable]
public class ReadAccessDeniedException : OperationFailedException
{
    private ReadAccessDeniedException(string message, string deniedCkTypeId) : base(message)
    {
        DeniedCkTypeId = deniedCkTypeId;
    }

    /// <summary>Runtime full name of the type the caller may not read in full.</summary>
    public string DeniedCkTypeId { get; }

    /// <summary>A subscription on <paramref name="watchedCkTypeId" /> is refused.</summary>
    /// <param name="watchedCkTypeId">Runtime full name of the watched type</param>
    /// <param name="deniedCkTypeId">Runtime full name of the type (the watched one or a derived one) that is denied</param>
    public static ReadAccessDeniedException Subscription(string watchedCkTypeId, string deniedCkTypeId)
    {
        return new ReadAccessDeniedException(
            $"Access denied: missing read permission on '{deniedCkTypeId}' for a subscription on '{watchedCkTypeId}'.",
            deniedCkTypeId);
    }
}
