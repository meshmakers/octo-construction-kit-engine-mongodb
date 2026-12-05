
using Meshmakers.Common.Shared;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.Geospatial.Geometry;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories.Entities;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.Entities;
using MongoDB.Driver;
using MongoDB.Driver.GeoJsonObjectModel;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

public class RtEntityMongoDataSourceMapper<TEntity> : IMongoDataSourceMapper<OctoObjectId, TEntity>,
    IMongoDocumentReadNormalizer<TEntity> where TEntity : RtEntity, new()
{
    private readonly ICkCacheService? _ckCacheService;
    private readonly string? _tenantId;

    /// <summary>
    ///     Mapper without read normalisation (collection management, index maintenance).
    /// </summary>
    public RtEntityMongoDataSourceMapper()
    {
    }

    /// <summary>
    ///     Mapper whose collection reads normalise legacy strings in <c>Secret</c> slots to
    ///     <see cref="RtSecretValue.LegacyPlaintext" /> with the CK knowledge of the tenant (AB#5533).
    /// </summary>
    internal RtEntityMongoDataSourceMapper(ICkCacheService? ckCacheService, string tenantId)
    {
        _ckCacheService = ckCacheService;
        _tenantId = tenantId;
    }

    public string CollectionNamePrefix => "RtEntity";

    void IMongoDocumentReadNormalizer<TEntity>.NormalizeAfterRead(IEnumerable<TEntity> documents)
    {
        if (_ckCacheService == null || _tenantId == null)
        {
            return;
        }

        // One normaliser per read operation: it caches the per-type Secret shape and is not shared
        // between concurrent reads.
        new SecretAttributeReadNormalizer(_ckCacheService, _tenantId).Normalize(documents);
    }

    public OctoObjectId GetId(TEntity document)
    {
        return document.RtId;
    }

    public UpdateDefinition<TEntity> ApplyUpdate(TEntity document)
    {
        List<UpdateDefinition<TEntity>> list = [];
        foreach (var attributeToApply in document.Attributes)
        {
            // A generated record subclass is stored as the plain record it is (the boxed $set value would be refused).
            var value = RtRecordValueNormalizer.ToStorable(attributeToApply.Value);
            if (value is Point p)
            {
               value = GeoJson.Point(GeoJson.Position(p.Coordinates.Longitude, p.Coordinates.Latitude));
            }

            list.Add(Builders<TEntity>.Update.Set("attributes." + attributeToApply.Key.ToCamelCase(), value));
        }

        if (document.RtChangedDateTime.HasValue)
        {
            list.Add(Builders<TEntity>.Update.Set("rtChangedDateTime", document.RtChangedDateTime.Value));
        }
        
        if (!string.IsNullOrWhiteSpace(document.RtWellKnownName))
        {
            list.Add(Builders<TEntity>.Update.Set("rtWellKnownName", document.RtWellKnownName));
        }

        // Display fields are engine-computed (AB#4811): null on the partial document means
        // "not recomputed, leave unchanged"; an empty string is the explicit clear sentinel
        // written by the update recompute when a rule evaluates to no value.
        if (document.RtDisplayName != null)
        {
            list.Add(document.RtDisplayName.Length == 0
                ? Builders<TEntity>.Update.Unset("rtDisplayName")
                : Builders<TEntity>.Update.Set("rtDisplayName", document.RtDisplayName));
        }

        if (document.RtDisplayDescription != null)
        {
            list.Add(document.RtDisplayDescription.Length == 0
                ? Builders<TEntity>.Update.Unset("rtDisplayDescription")
                : Builders<TEntity>.Update.Set("rtDisplayDescription", document.RtDisplayDescription));
        }

        if (document.RtState.HasValue)
        {
            list.Add(Builders<TEntity>.Update.Set("rtState", document.RtState.Value));
        }

        if (document.RtArchivedDateTime.HasValue)
        {
            list.Add(Builders<TEntity>.Update.Set("rtArchivedDateTime", document.RtArchivedDateTime.Value));
        }
        
        list.Add(Builders<TEntity>.Update.Inc("rtVersion", 1));

        return Builders<TEntity>.Update.Combine(list);
    }
}

public class LockMongoDataSourceMapper : IMongoDataSourceMapper<string, SysLock>
{
    public string CollectionNamePrefix => Generic.InfrastructureCollections.SysLock;

    public string GetId(SysLock document)
    {
        return document.Id;
    }

    public UpdateDefinition<SysLock> ApplyUpdate(SysLock document)
    {
        var update = Builders<SysLock>.Update;
        List<UpdateDefinition<SysLock>> list =
        [
            update.Set(p => p.Id, document.Id),
            update.Set(p => p.CreationDateTime, document.CreationDateTime)
        ];

        return update.Combine(list);
    }
}

public class CkModelMongoDataSourceMapper : IMongoDataSourceMapper<CkModelId, CkModel>
{
    public string CollectionNamePrefix => nameof(CkModel);

    public CkModelId GetId(CkModel document)
    {
        return document.Id;
    }

    public UpdateDefinition<CkModel> ApplyUpdate(CkModel document)
    {
        var update = Builders<CkModel>.Update;
        List<UpdateDefinition<CkModel>> list =
        [
            update.Set(p => p.ModelState, document.ModelState),
            update.Set(p => p.Dependencies, document.Dependencies),
            // AB#5665: keep the range-retaining dependencies on a full update as well. Review L19: unset instead
            // of writing an explicit null, so classic documents keep their pre-v2 shape.
            document.DependencyRanges == null
                ? update.Unset(p => p.DependencyRanges)
                : update.Set(p => p.DependencyRanges, document.DependencyRanges),
            // CK v2 (AB#5584)
            document.CkLanguage == null
                ? update.Unset(p => p.CkLanguage)
                : update.Set(p => p.CkLanguage, document.CkLanguage),
            // CK v2 (AB#5909)
            document.MinEngineVersion == null
                ? update.Unset(p => p.MinEngineVersion)
                : update.Set(p => p.MinEngineVersion, document.MinEngineVersion),
            // AB#6674: the re-validation reason; unset (not an explicit null) so documents of models that are not
            // failed keep their shape, and a full update never leaves a stale reason behind.
            document.ResolveFailedReason == null
                ? update.Unset(p => p.ResolveFailedReason)
                : update.Set(p => p.ResolveFailedReason, document.ResolveFailedReason)
        ];

        return update.Combine(list);
    }
}

public class CkTypeMongoDataSourceMapper : IMongoDataSourceMapper<CkId<CkTypeId>, CkType>
{
    public string CollectionNamePrefix => nameof(CkType);

    public CkId<CkTypeId> GetId(CkType document)
    {
        return document.CkTypeId;
    }

    public UpdateDefinition<CkType> ApplyUpdate(CkType document)
    {
        var update = Builders<CkType>.Update;
        List<UpdateDefinition<CkType>> list =
        [
            update.Set(p => p.Attributes, document.Attributes),
            update.Set(p => p.CkModelId, document.CkModelId),
            update.Set(p => p.ModelState, document.ModelState),
            update.Set(p => p.EnableChangeStreamPreAndPostImages, document.EnableChangeStreamPreAndPostImages),
            update.Set(p => p.Indexes, document.Indexes),
            update.Set(p => p.IsAbstract, document.IsAbstract),
            update.Set(p => p.IsFinal, document.IsFinal),
            // CK v2 (AB#5669): defensive — the import bulk-inserts, but UpdateOne/UpdateMany go through here.
            // Review N9: unset instead of writing an explicit null, so classic CkType documents keep their shape.
            document.Methods == null
                ? update.Unset(p => p.Methods)
                : update.Set(p => p.Methods, document.Methods),
            // CK v2 Phase 1 (AB#5915): Unset when null, so a full update keeps the v1 document shape.
            document.Visibility == null ? update.Unset(p => p.Visibility) : update.Set(p => p.Visibility, document.Visibility),
            document.Derivable == null ? update.Unset(p => p.Derivable) : update.Set(p => p.Derivable, document.Derivable),
            // AB#8574: Unset when null, so a full update keeps the document shape of an unrestricted type and removes a
            // block the new model version dropped.
            document.WriteAccess == null
                ? update.Unset(p => p.WriteAccess)
                : update.Set(p => p.WriteAccess, document.WriteAccess)
        ];

        return update.Combine(list);
    }
}

public class CkRecordMongoDataSourceMapper : IMongoDataSourceMapper<CkId<CkRecordId>, CkRecord>
{
    public string CollectionNamePrefix => nameof(CkRecord);

    public CkId<CkRecordId> GetId(CkRecord document)
    {
        return document.CkRecordId;
    }

    public UpdateDefinition<CkRecord> ApplyUpdate(CkRecord document)
    {
        var update = Builders<CkRecord>.Update;
        List<UpdateDefinition<CkRecord>> list =
        [
            update.Set(p => p.Attributes, document.Attributes),
            update.Set(p => p.CkModelId, document.CkModelId),
            update.Set(p => p.ModelState, document.ModelState),
            update.Set(p => p.IsAbstract, document.IsAbstract),
            update.Set(p => p.IsFinal, document.IsFinal),
            // AB#5533: keep the record key in sync on update.
            update.Set(p => p.RecordKey, document.RecordKey),
            // CK v2 Phase 1 (AB#5915): Unset when null, so a full update keeps the v1 document shape.
            document.Visibility == null ? update.Unset(p => p.Visibility) : update.Set(p => p.Visibility, document.Visibility),
            document.Derivable == null ? update.Unset(p => p.Derivable) : update.Set(p => p.Derivable, document.Derivable)
        ];

        return update.Combine(list);
    }
}

public class CkEnumMongoDataSourceMapper : IMongoDataSourceMapper<CkId<CkEnumId>, CkEnum>
{
    public string CollectionNamePrefix => nameof(CkEnum);

    public CkId<CkEnumId> GetId(CkEnum document)
    {
        return document.CkEnumId;
    }

    public UpdateDefinition<CkEnum> ApplyUpdate(CkEnum document)
    {
        var update = Builders<CkEnum>.Update;
        List<UpdateDefinition<CkEnum>> list =
        [
            update.Set(p => p.CkModelId, document.CkModelId),
            update.Set(p => p.ModelState, document.ModelState),
            update.Set(p => p.UseFlags, document.UseFlags),
            update.Set(p => p.IsExtensible, document.IsExtensible),
            update.Set(p => p.Values, document.Values),
            // CK v2 Phase 1 (AB#5915): Unset when null, so a full update keeps the v1 document shape.
            document.Visibility == null ? update.Unset(p => p.Visibility) : update.Set(p => p.Visibility, document.Visibility)
        ];

        return update.Combine(list);
    }
}

public class CkAttributeMongoDataSourceMapper : IMongoDataSourceMapper<CkId<CkAttributeId>, CkAttribute>
{
    public string CollectionNamePrefix => nameof(CkAttribute);

    public CkId<CkAttributeId> GetId(CkAttribute document)
    {
        return document.CkAttributeId;
    }

    public UpdateDefinition<CkAttribute> ApplyUpdate(CkAttribute document)
    {
        var update = Builders<CkAttribute>.Update;
        List<UpdateDefinition<CkAttribute>> list =
        [
            update.Set(p => p.CkModelId, document.CkModelId),
            update.Set(p => p.ModelState, document.ModelState),
            update.Set(p => p.AttributeValueType, document.AttributeValueType),
            update.Set(p => p.DefaultValues, document.DefaultValues),
            update.Set(p => p.ValueCkEnumId, document.ValueCkEnumId),
            update.Set(p => p.ValueCkRecordId, document.ValueCkRecordId),
            update.Set(p => p.Description, document.Description),
            // CK v2 Phase 1 (AB#5915): Unset when null, so a full update keeps the v1 document shape.
            document.Visibility == null ? update.Unset(p => p.Visibility) : update.Set(p => p.Visibility, document.Visibility),
            // CK v2 (AB#6269): same rule for the security-sensitivity marker.
            document.SecuritySensitive == null
                ? update.Unset(p => p.SecuritySensitive)
                : update.Set(p => p.SecuritySensitive, document.SecuritySensitive)
        ];

        return update.Combine(list);
    }
}

public class CkAssociationRoleMongoDataSourceMapper : IMongoDataSourceMapper<CkId<CkAssociationRoleId>, CkAssociationRole>
{
    public string CollectionNamePrefix => nameof(CkAssociationRole);

    public CkId<CkAssociationRoleId> GetId(CkAssociationRole document)
    {
        return document.RoleId;
    }

    public UpdateDefinition<CkAssociationRole> ApplyUpdate(CkAssociationRole document)
    {
        var update = Builders<CkAssociationRole>.Update;
        List<UpdateDefinition<CkAssociationRole>> list =
        [
            update.Set(p => p.CkModelId, document.CkModelId),
            update.Set(p => p.ModelState, document.ModelState),
            update.Set(p => p.InboundName, document.InboundName),
            update.Set(p => p.OutboundName, document.OutboundName),
            update.Set(p => p.InboundMultiplicity, document.InboundMultiplicity),
            update.Set(p => p.OutboundMultiplicity, document.OutboundMultiplicity),
            update.Set(p => p.Attributes, document.Attributes),
            // CK v2 Phase 1 (AB#5915): Unset when null, so a full update keeps the v1 document shape.
            document.Visibility == null ? update.Unset(p => p.Visibility) : update.Set(p => p.Visibility, document.Visibility)
        ];

        return update.Combine(list);
    }
}

public class CkTypeAssociationMongoDataSourceMapper : IMongoDataSourceMapper<OctoObjectId, CkTypeAssociation>
{
    public string CollectionNamePrefix => nameof(CkTypeAssociation);

    public OctoObjectId GetId(CkTypeAssociation document)
    {
        return document.AssociationId;
    }

    public UpdateDefinition<CkTypeAssociation> ApplyUpdate(CkTypeAssociation document)
    {
        var update = Builders<CkTypeAssociation>.Update;
        List<UpdateDefinition<CkTypeAssociation>> list =
        [
            update.Set(p => p.CkModelId, document.CkModelId),
            update.Set(p => p.ModelState, document.ModelState),
            update.Set(p => p.RoleId, document.RoleId),
            update.Set(p => p.OriginCkTypeId, document.OriginCkTypeId),
            update.Set(p => p.TargetCkTypeId, document.TargetCkTypeId),
            update.Set(p => p.TargetCkAttributeIds, document.TargetCkAttributeIds),
            // CK v2 Phase 1 (AB#5915): Unset when null, so a full update keeps the v1 document shape.
            document.TargetCkInterfaceId == null ? update.Unset(p => p.TargetCkInterfaceId) : update.Set(p => p.TargetCkInterfaceId, document.TargetCkInterfaceId)
        ];

        return update.Combine(list);
    }
}

public class CkTypeInheritanceMongoDataSourceMapper : IMongoDataSourceMapper<OctoObjectId, CkTypeInheritance>
{
    public string CollectionNamePrefix => nameof(CkTypeInheritance);

    public OctoObjectId GetId(CkTypeInheritance document)
    {
        return document.InheritanceId;
    }

    public UpdateDefinition<CkTypeInheritance> ApplyUpdate(CkTypeInheritance document)
    {
        var update = Builders<CkTypeInheritance>.Update;
        List<UpdateDefinition<CkTypeInheritance>> list =
        [
            update.Set(p => p.CkModelId, document.CkModelId),
            update.Set(p => p.ModelState, document.ModelState),
            update.Set(p => p.BaseCkTypeId, document.BaseCkTypeId),
            update.Set(p => p.InheritorCkTypeId, document.InheritorCkTypeId)
        ];

        return update.Combine(list);
    }
}

/// <summary>
///     CK v2 (AB#5667): collection <c>CkInterface</c>.
/// </summary>
public class CkInterfaceMongoDataSourceMapper : IMongoDataSourceMapper<CkId<CkInterfaceId>, CkInterface>
{
    public string CollectionNamePrefix => nameof(CkInterface);

    public CkId<CkInterfaceId> GetId(CkInterface document)
    {
        return document.CkInterfaceId;
    }

    public UpdateDefinition<CkInterface> ApplyUpdate(CkInterface document)
    {
        var update = Builders<CkInterface>.Update;
        List<UpdateDefinition<CkInterface>> list =
        [
            update.Set(p => p.CkModelId, document.CkModelId),
            update.Set(p => p.ModelState, document.ModelState),
            update.Set(p => p.Description, document.Description),
            update.Set(p => p.Attributes, document.Attributes),
            // CK v2 Phase 1 (AB#5915): Unset when null, so a full update keeps the v1 document shape.
            document.Extends == null ? update.Unset(p => p.Extends) : update.Set(p => p.Extends, document.Extends),
            document.Associations == null ? update.Unset(p => p.Associations) : update.Set(p => p.Associations, document.Associations),
            document.Methods == null ? update.Unset(p => p.Methods) : update.Set(p => p.Methods, document.Methods),
            document.Deprecated == null ? update.Unset(p => p.Deprecated) : update.Set(p => p.Deprecated, document.Deprecated),
            document.Visibility == null ? update.Unset(p => p.Visibility) : update.Set(p => p.Visibility, document.Visibility)
        ];

        return update.Combine(list);
    }
}

/// <summary>
///     CK v2 (AB#5667): collection <c>CkTypeInterfaceImplementation</c>.
/// </summary>
public class CkTypeInterfaceImplementationMongoDataSourceMapper
    : IMongoDataSourceMapper<OctoObjectId, CkTypeInterfaceImplementation>
{
    public string CollectionNamePrefix => nameof(CkTypeInterfaceImplementation);

    public OctoObjectId GetId(CkTypeInterfaceImplementation document)
    {
        return document.ImplementationId;
    }

    public UpdateDefinition<CkTypeInterfaceImplementation> ApplyUpdate(CkTypeInterfaceImplementation document)
    {
        var update = Builders<CkTypeInterfaceImplementation>.Update;
        List<UpdateDefinition<CkTypeInterfaceImplementation>> list =
        [
            update.Set(p => p.CkModelId, document.CkModelId),
            update.Set(p => p.ModelState, document.ModelState),
            update.Set(p => p.CkTypeId, document.CkTypeId),
            update.Set(p => p.CkInterfaceId, document.CkInterfaceId),
            update.Set(p => p.Position, document.Position)
        ];

        return update.Combine(list);
    }
}

public class CkRecordInheritanceMongoDataSourceMapper : IMongoDataSourceMapper<OctoObjectId, CkRecordInheritance>
{
    public string CollectionNamePrefix => nameof(CkRecordInheritance);

    public OctoObjectId GetId(CkRecordInheritance document)
    {
        return document.InheritanceId;
    }

    public UpdateDefinition<CkRecordInheritance> ApplyUpdate(CkRecordInheritance document)
    {
        var update = Builders<CkRecordInheritance>.Update;
        List<UpdateDefinition<CkRecordInheritance>> list =
        [
            update.Set(p => p.CkModelId, document.CkModelId),
            update.Set(p => p.ModelState, document.ModelState),
            update.Set(p => p.BaseCkRecordId, document.BaseCkRecordId),
            update.Set(p => p.InheritorCkRecordId, document.InheritorCkRecordId)
        ];

        return update.Combine(list);
    }
}

public class RtAssociationMongoDataSourceMapper : IMongoDataSourceMapper<OctoObjectId, RtAssociation>
{
    public string CollectionNamePrefix => nameof(RtAssociation);

    public OctoObjectId GetId(RtAssociation document)
    {
        return document.AssociationId;
    }

    /// <summary>
    ///     Builds a partial update from the fields the document sets, like the entity mapper: an unset key field
    ///     (empty object id, null ck id) and a null state leave the stored value alone. A partial document such as the
    ///     archive of an entity's edges (only <see cref="RtAssociation.RtState" />) must never overwrite the keys of
    ///     the edges it matches with empty values: the edges would lose their ends, stay active and collide with each
    ///     other on the unique association index.
    /// </summary>
    /// <exception cref="ArgumentException">The document sets no field, so there is nothing to update.</exception>
    public UpdateDefinition<RtAssociation> ApplyUpdate(RtAssociation document)
    {
        var update = Builders<RtAssociation>.Update;
        List<UpdateDefinition<RtAssociation>> list = [];

        if (document.OriginRtId != OctoObjectId.Empty)
        {
            list.Add(update.Set(p => p.OriginRtId, document.OriginRtId));
        }

        // The ck id properties are declared non-nullable but are null on a partial document.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (document.OriginCkTypeId != null)
        {
            list.Add(update.Set(p => p.OriginCkTypeId, document.OriginCkTypeId));
        }

        if (document.TargetRtId != OctoObjectId.Empty)
        {
            list.Add(update.Set(p => p.TargetRtId, document.TargetRtId));
        }

        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (document.TargetCkTypeId != null)
        {
            list.Add(update.Set(p => p.TargetCkTypeId, document.TargetCkTypeId));
        }

        if (document.AssociationRoleId != null)
        {
            list.Add(update.Set(p => p.AssociationRoleId, document.AssociationRoleId));
        }

        if (document.RtState.HasValue)
        {
            list.Add(update.Set(p => p.RtState, document.RtState));
        }

        if (list.Count == 0)
        {
            throw new ArgumentException("The association update sets no field.", nameof(document));
        }

        return update.Combine(list);
    }
}
