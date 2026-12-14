namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Services;

/// <summary>
///     AB#10878: a CK cache load was refused because its snapshot holds CK models in state <c>Importing</c> (an import
///     or in-place upgrade was between the replacement of the installed row and the state flip). Nothing was published.
/// </summary>
public sealed class CkModelsImportingException : Exception
{
    /// <summary>Creates the exception for the names of the models in state <c>Importing</c>.</summary>
    public CkModelsImportingException(IReadOnlyCollection<string> modelNames)
        : base($"The CK models {string.Join(", ", modelNames)} are being imported; the CK cache was not loaded.")
    {
        ModelNames = modelNames;
    }

    /// <summary>The names (without version) of the models in state <c>Importing</c>.</summary>
    public IReadOnlyCollection<string> ModelNames { get; }
}
