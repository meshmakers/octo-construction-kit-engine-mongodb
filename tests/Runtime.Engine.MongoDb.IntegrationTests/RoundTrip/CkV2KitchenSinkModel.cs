using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb.IntegrationTests.RoundTrip;

/// <summary>
///     CK language 2 kitchen-sink model built in C# (contract §3.4, extended in Phase 1): every new construct with every field set.
///     <list type="bullet">
///         <item><c>ckLanguage: 2</c></item>
///         <item>Interface <c>Named-1</c> (required <c>Name</c>, optional <c>Alias</c>) and <c>Coded-1</c> (<c>Code</c>)</item>
///         <item>
///             Types: abstract <c>Thing</c> implements Named; <c>Gadget</c> derives from Thing (inherits Named)
///             and implements Coded; unrelated <c>Widget</c> implements Named
///         </item>
///         <item>All four <c>access</c> values on type, record and association-role assignments</item>
///         <item>Method <c>ChangePassword-2</c> with every field set and the minimal <c>Ping-1</c></item>
///     </list>
/// </summary>
internal static class CkV2KitchenSinkModel
{
    internal static readonly CkModelId ModelId = new("KitchenSinkCs-1.0.0");

    internal static CkCompiledModelRoot Build(CkModelId systemId, CkModelId? modelId = null)
    {
        var id = modelId ?? ModelId;
        CkId<CkAttributeId> Attribute(string name) => new(id, new CkAttributeId($"{name}-1"));
        CkId<CkInterfaceId> Interface(string name) => new(id, new CkInterfaceId($"{name}-1"));

        CkTypeAttributeDto Assign(string name, CkAttributeAccessDto? access, bool isOptional = true) => new()
        {
            CkAttributeId = Attribute(name), AttributeName = name, IsOptional = isOptional, Access = access
        };

        var method = RoundTripMethods.Full(id);

        return new CkCompiledModelRoot
        {
            ModelId = id,
            Description = "CK language 2 kitchen sink",
            CkLanguage = 2,
            // AB#6295: acknowledgements are publish-time metadata; the reflection gate lists the property in its
            // AllowList, and this value proves the allow-list entry (without it the gate reports the property).
            Compatibility = new CkCompatibilityDto
            {
                Acknowledge = [new CkAcknowledgeDto { Change = "TypeAttribute:Account-1/PasswordHash#Modified:access", Reason = "kitchen sink" }]
            },
            Dependencies = [systemId],
            // Phase 1: range-retaining dependency (F1.1-S2) and the minEngineVersion the compiler writes for v2.
            DependencyRanges =
            [
                new CkModelDependencyDto
                {
                    Range = new CkModelIdVersionRange(systemId.Name,
                        $"[{systemId.Version.Major}.0,{systemId.Version.Major + 1}.0)"),
                    Floor = systemId.Version.ToString(),
                    // AB#4472: non-empty usedSurface so the reflection gate covers it
                    UsedSurface = [$"{systemId.Name}@{systemId.Version.Major}/Entity-1", $"{systemId.Name}@{systemId.Version.Major}/Name-1"],
                    UsedSurfaceHash = "sha256:" + new string('0', 64)
                }
            ],
            MinEngineVersion = "3.4.0",
            Attributes =
            [
                new CkAttributeDto { AttributeId = new CkAttributeId("Name-1"), ValueType = AttributeValueTypesDto.String },
                new CkAttributeDto { AttributeId = new CkAttributeId("Alias-1"), ValueType = AttributeValueTypesDto.String, SecuritySensitive = true },
                // AB#6334 (129): internal elements are only referenced by internal ones (Hint by Widget).
                new CkAttributeDto { AttributeId = new CkAttributeId("Hint-1"), ValueType = AttributeValueTypesDto.String, Visibility = CkVisibilityDto.Internal },
                new CkAttributeDto { AttributeId = new CkAttributeId("Code-1"), ValueType = AttributeValueTypesDto.String },
                new CkAttributeDto
                {
                    AttributeId = new CkAttributeId("Secret-1"), ValueType = AttributeValueTypesDto.String,
                    Ownership = AttributeOwnershipDto.Secret
                },
                new CkAttributeDto
                {
                    AttributeId = new CkAttributeId("Mode-1"), ValueType = AttributeValueTypesDto.Enum,
                    ValueCkEnumId = new CkId<CkEnumId>(id, new CkEnumId("Mode-1"))
                }
            ],
            Enums =
            [
                new CkEnumDto
                {
                    EnumId = new CkEnumId("Mode-1"),
                    Visibility = CkVisibilityDto.Public,
                    Values =
                    [
                        new CkEnumValueDto { Key = 0, Name = "Fast" },
                        new CkEnumValueDto { Key = 1, Name = "Safe" }
                    ]
                }
            ],
            Records =
            [
                new CkRecordDto
                {
                    RecordId = new CkRecordId("Address-1"),
                    Derivable = CkDerivableDto.Any,
                    Attributes =
                    [
                        Assign("Name", null),
                        Assign("Alias", CkAttributeAccessDto.ReadOnly),
                        Assign("Code", CkAttributeAccessDto.MethodOnly),
                        Assign("Secret", CkAttributeAccessDto.Hidden)
                    ]
                },
                // AB#6334: an internal record (Address is the value of a public method parameter, so it is public).
                new CkRecordDto
                {
                    RecordId = new CkRecordId("Memo-1"),
                    Visibility = CkVisibilityDto.Internal,
                    Attributes = [Assign("Name", null)]
                }
            ],
            Interfaces =
            [
                new CkInterfaceDto
                {
                    InterfaceId = new CkInterfaceId("Named-1"),
                    Description = "things with a name",
                    Attributes =
                    [
                        new CkInterfaceAttributeDto { CkAttributeId = Attribute("Name"), AttributeName = "Name" },
                        new CkInterfaceAttributeDto
                        {
                            CkAttributeId = Attribute("Alias"), AttributeName = "Alias", IsOptional = true
                        }
                    ]
                },
                new CkInterfaceDto
                {
                    InterfaceId = new CkInterfaceId("Coded-1"),
                    Visibility = CkVisibilityDto.Internal,
                    Attributes = [new CkInterfaceAttributeDto { CkAttributeId = Attribute("Code"), AttributeName = "Code" }]
                },
                // Phase 1 interface completion (F1.1-S5): extends, association and method members, deprecated.
                new CkInterfaceDto
                {
                    InterfaceId = new CkInterfaceId("Labeled-1"),
                    // AB#6334/AB#6335: internal — it uses the internal role Link and declares an internal method.
                    Visibility = CkVisibilityDto.Internal,
                    Extends = [Interface("Named")],
                    Attributes =
                    [
                        new CkInterfaceAttributeDto { CkAttributeId = Attribute("Code"), AttributeName = "Code", IsOptional = true }
                    ],
                    Associations =
                    [
                        new CkInterfaceAssociationDto
                        {
                            CkRoleId = new CkId<CkAssociationRoleId>(id, new CkAssociationRoleId("Link-1")),
                            TargetCkInterfaceId = Interface("Named"),
                            Multiplicity = MultiplicitiesDto.N,
                            IsOptional = true
                        }
                    ],
                    Methods = [new CkMethodDto { MethodId = "Relabel-1", Visibility = CkVisibilityDto.Internal }]
                },
                new CkInterfaceDto
                {
                    InterfaceId = new CkInterfaceId("Legacy-1"),
                    Visibility = CkVisibilityDto.Internal,
                    Deprecated = true,
                    Extends = [Interface("Labeled")],
                    Methods = [new CkMethodDto { MethodId = "Tag-1", Kind = CkMethodKindDto.Static }]
                }
            ],
            AssociationRoles =
            [
                new CkAssociationRoleDto
                {
                    AssociationRoleId = new CkAssociationRoleId("Link-1"),
                    Visibility = CkVisibilityDto.Internal,
                    InboundName = "LinkedFrom",
                    OutboundName = "LinksTo",
                    InboundMultiplicity = MultiplicitiesDto.N,
                    OutboundMultiplicity = MultiplicitiesDto.N,
                    Attributes =
                    [
                        Assign("Alias", CkAttributeAccessDto.ReadWrite),
                        Assign("Code", CkAttributeAccessDto.ReadOnly),
                        Assign("Mode", CkAttributeAccessDto.MethodOnly),
                        // Hidden is not allowed on association roles (engine rule 108, Phase 1).
                        Assign("Secret", CkAttributeAccessDto.ReadOnly)
                    ]
                }
            ],
            Types =
            [
                new CkCompiledTypeDto
                {
                    TypeId = new CkTypeId("Thing-1"),
                    Derivable = CkDerivableDto.Model,
                    IsAbstract = true,
                    // AB#8574: a declared write restriction (both lists) must survive import -> Mongo -> read-back.
                    WriteAccess = new CkTypeWriteAccessDto
                    {
                        Principals = [CkWritePrincipals.Interactive], Channels = ["KitchenSink.Tools/Writer"]
                    },
                    DerivedFromCkTypeId = new CkId<CkTypeId>(systemId, new CkTypeId("Entity-1")),
                    Implements = [Interface("Named")],
                    Attributes =
                    [
                        Assign("Name", CkAttributeAccessDto.ReadWrite, isOptional: false),
                        Assign("Alias", CkAttributeAccessDto.ReadOnly),
                        Assign("Secret", CkAttributeAccessDto.Hidden)
                    ],
                    Methods = [method, RoundTripMethods.Static(), new CkMethodDto { MethodId = "Ping-1", Visibility = CkVisibilityDto.Internal }]
                },
                new CkCompiledTypeDto
                {
                    TypeId = new CkTypeId("Gadget-1"),
                    // AB#6334: internal — it implements the internal Coded-1 and uses the internal role Link.
                    Visibility = CkVisibilityDto.Internal,
                    IsCollectionRoot = true,
                    DerivedFromCkTypeId = new CkId<CkTypeId>(id, new CkTypeId("Thing-1")),
                    Implements = [Interface("Coded")],
                    // Required interface member (Coded.Code) → required on the implementing type (rule 97).
                    Attributes = [Assign("Code", CkAttributeAccessDto.MethodOnly, isOptional: false)],
                    Associations =
                    [
                        new CkTypeAssociationDto
                        {
                            CkRoleId = new CkId<CkAssociationRoleId>(id, new CkAssociationRoleId("Link-1")),
                            TargetCkTypeId = new CkId<CkTypeId>(id, new CkTypeId("Widget-1")),
                            // Phase 1: narrowed to an interface Widget implements.
                            TargetCkInterfaceId = Interface("Named")
                        }
                    ]
                },
                new CkCompiledTypeDto
                {
                    TypeId = new CkTypeId("Widget-1"),
                    Visibility = CkVisibilityDto.Internal,
                    IsCollectionRoot = true,
                    DerivedFromCkTypeId = new CkId<CkTypeId>(systemId, new CkTypeId("Entity-1")),
                    Implements = [Interface("Named")],
                    Attributes =
                    [
                        Assign("Name", null, isOptional: false),
                        Assign("Mode", CkAttributeAccessDto.ReadOnly),
                        Assign("Hint", null)
                    ],
                    // AB#7024: the static method that replaces the generic create of the (concrete) type.
                    Methods = [RoundTripMethods.ReplacesGenericCreate()]
                }
            ]
        };
    }
}

/// <summary>
///     Shared method fixtures of the CK v2 persistence tests.
/// </summary>
internal static class RoundTripMethods
{
    /// <summary>
    ///     A static method (the only non-default <see cref="CkMethodKindDto" />) and the pipeline-handled method of the
    ///     kitchen sink. A method with a <c>sensitive</c> parameter cannot be a pipeline method (compiler message 132,
    ///     AB#7004), so <see cref="Full" /> uses the service handler and this one carries the pipeline handler.
    /// </summary>
    internal static CkMethodDto Static() => new()
    {
        MethodId = "Reindex-1", Kind = CkMethodKindDto.Static, Authorization = new CkMethodAuthorizationDto
        {
            Roles = ["UserManagement"]
        },
        Execution = new CkMethodExecutionDto
        {
            // AB#6926: an explicitly declared default mode is persisted as declared (pipeline handlers are sync only).
            TimeoutSeconds = 60, Handler = CkMethodHandlers.Pipeline, Mode = CkMethodModes.Sync
        }
    };

    /// <summary>
    ///     AB#7024: the static method that replaces the generic create of its type (allowed on a concrete type only,
    ///     at most one per type).
    /// </summary>
    internal static CkMethodDto ReplacesGenericCreate() => new()
    {
        MethodId = "Provision-1", Kind = CkMethodKindDto.Static, ReplacesGenericCreate = true
    };

    /// <summary>A method with every field of <see cref="CkMethodDto" /> and its parts set.</summary>
    internal static CkMethodDto Full(CkModelId modelId) => new()
    {
        MethodId = "ChangePassword-2",
        // Instance (the default): allowSelf requires a target entity (rule 104). Kind is covered by Static().
        Description = "changes the password",
        Parameters =
        [
            new CkMethodParameterDto
            {
                Name = "newPassword", ValueType = AttributeValueTypesDto.String, IsOptional = true, Sensitive = true,
                Description = "the new one"
            },
            new CkMethodParameterDto
            {
                Name = "address", ValueType = AttributeValueTypesDto.Record,
                ValueCkRecordId = new CkId<CkRecordId>(modelId, new CkRecordId("Address-1"))
            },
            new CkMethodParameterDto
            {
                Name = "mode", ValueType = AttributeValueTypesDto.Enum,
                ValueCkEnumId = new CkId<CkEnumId>(modelId, new CkEnumId("Mode-1"))
            }
        ],
        Result = new CkMethodResultDto
        {
            ValueType = AttributeValueTypesDto.Enum,
            ValueCkEnumId = new CkId<CkEnumId>(modelId, new CkEnumId("Mode-1")),
            // AB#7006: the whole result is sensitive (allowed with the service handler this method uses).
            Sensitive = true
        },
        Errors = [new CkMethodErrorDto { Code = "PASSWORD_POLICY_VIOLATION", Description = "too weak" }],
        Authorization = new CkMethodAuthorizationDto
        {
            Roles = ["UserManagement"], AllowSelf = true, Scopes = ["octo_api", "extra"],
            DataAccess = CkMethodDataAccessDto.Read,
            // A set caller key must survive import -> Mongo -> read-back (reflection gate).
            AllowParentTenantAdministration = true
        },
        Execution = new CkMethodExecutionDto
        {
            // AB#6926: async (allowed with the service handler, also together with idempotent).
            TimeoutSeconds = 30, Idempotent = true, Handler = CkMethodHandlers.Service, Mode = CkMethodModes.Async
        }
    };
}
