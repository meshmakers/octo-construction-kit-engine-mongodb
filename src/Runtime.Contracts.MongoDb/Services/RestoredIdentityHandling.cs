namespace Meshmakers.Octo.Runtime.Contracts.MongoDb.Services;

/// <summary>
///     What a tenant restore did with the identity data (users, roles, groups, clients, identity providers and the other
///     <c>System.Identity</c> entities) of the archive. Shadow users and clients (<c>xt_</c>), client mirror copies,
///     persisted OAuth tokens, authorizations, grants and sessions, data protection keys and verified external identifiers
///     are never taken over, whatever the handling: only the identity service writes the last two, so users enroll their
///     channel identifiers again after any restore.
/// </summary>
public enum RestoredIdentityHandling
{
    /// <summary>
    ///     The archive records the restoring tenant of this installation as its source: its identity data is kept, except
    ///     what is never taken over.
    /// </summary>
    KeptFromOwnArchive,

    /// <summary>
    ///     The archive records another tenant or installation, or no source at all: its identity data is dropped, and a
    ///     restore over an existing tenant keeps that tenant's identity data.
    /// </summary>
    DroppedForeignArchive,

    /// <summary>The archive is foreign and the caller opted in with <c>keepIdentity</c>: its identity data is taken over.</summary>
    TakenOverByKeepIdentity
}
