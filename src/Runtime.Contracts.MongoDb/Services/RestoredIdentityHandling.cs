namespace Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;

/// <summary>What a tenant restore did with the <c>System.Identity</c> data of the archive.</summary>
public enum RestoredIdentityHandling
{
    KeptFromOwnArchive,
    DroppedForeignArchive,
    TakenOverByKeepIdentity
}
