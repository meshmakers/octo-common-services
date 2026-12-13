namespace Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;

/// <summary>What a <see cref="CkImportPreCheckRequest" /> asks the asset repository to judge.</summary>
public enum CkImportPreCheckKind
{
    /// <summary>An uploaded CK model file (compiled model, or a zip of a source draft) staged in the distributed cache.</summary>
    File = 0,

    /// <summary>One or more models of a CK catalog.</summary>
    Catalog = 1
}

/// <summary>
///     Asks the asset repository to run the pre-checks of a CK import (the same checks as its REST import endpoints:
///     draft compile, refusal of service-managed models, system compatibility, tenant upgrade guard, catalog lookup) and,
///     when it accepts, to write exactly the judged models into the tenant's distributed cache. The bot service sends it
///     from its import methods (<c>System.Bot/TenantRepository.ImportCk-1</c>, <c>ImportFromCatalog-1</c>) and queues the
///     import job only with the cache keys of an accepted answer. Answered with <see cref="CkImportPreCheckResponse" />.
/// </summary>
public record CkImportPreCheckRequest : CommandBaseRequest
{
    /// <summary>Constructor.</summary>
    /// <param name="tenantId">The tenant the models are imported into.</param>
    /// <param name="kind">File or catalog import.</param>
    public CkImportPreCheckRequest(string tenantId, CkImportPreCheckKind kind)
        : base(tenantId)
    {
        Kind = kind;
    }

    /// <summary>File or catalog import.</summary>
    public CkImportPreCheckKind Kind { get; }

    /// <summary>
    ///     <see cref="CkImportPreCheckKind.File" />: key of the staged upload in the tenant's distributed cache. The asset
    ///     repository only reads it; the sender deletes it.
    /// </summary>
    public string? StagedCacheKey { get; init; }

    /// <summary><see cref="CkImportPreCheckKind.File" />: the original file name (decides json, yaml or zip).</summary>
    public string? FileName { get; init; }

    /// <summary><see cref="CkImportPreCheckKind.File" />: the content type of the upload, when known.</summary>
    public string? ContentType { get; init; }

    /// <summary><see cref="CkImportPreCheckKind.Catalog" />: the catalog name.</summary>
    public string? CatalogName { get; init; }

    /// <summary><see cref="CkImportPreCheckKind.Catalog" />: the model ids in import order.</summary>
    public IReadOnlyList<string> ModelIds { get; init; } = [];

    /// <summary>Import even if it breaks an installed model; the caller's role was checked by the sender.</summary>
    public bool ForceBreakingUpdate { get; init; }

    /// <summary>
    ///     Who asked, for the WARN line of a forced breaking update (the sender's description of the validated caller,
    ///     never a token).
    /// </summary>
    public string? CallerDescription { get; init; }
}

/// <summary>
///     Answer to a <see cref="CkImportPreCheckRequest" />: accepted with the cache keys of the judged models (in import
///     order), or refused with a stable error code.
/// </summary>
public record CkImportPreCheckResponse
{
    /// <summary>Error code: a source draft does not compile.</summary>
    public const string CompileFailedCode = "CK_MODEL_COMPILE_FAILED";

    /// <summary>Error code: a service-managed model (<c>System</c>, <c>System.*</c>) is part of the import.</summary>
    public const string ServiceManagedCode = "CK_SERVICE_MANAGED_MODEL";

    /// <summary>Error code: the import would break an installed model and is not forced.</summary>
    public const string UpgradeBlockedCode = "CK_UPGRADE_BLOCKED";

    /// <summary>Error code: a model needs a System version the tenant does not have.</summary>
    public const string SystemIncompatibleCode = "CK_SYSTEM_INCOMPATIBLE";

    /// <summary>Error code: a catalog model was not found.</summary>
    public const string CatalogModelNotFoundCode = "CK_CATALOG_MODEL_NOT_FOUND";

    /// <summary>Error code: the request or the file is not valid (unreadable model, missing catalog name, ...).</summary>
    public const string InvalidCode = "CK_IMPORT_INVALID";

    /// <summary><c>true</c> when the import may be queued with <see cref="CacheKeys" />.</summary>
    public bool Accepted { get; init; }

    /// <summary>Cache keys of the judged models in import order; empty when refused.</summary>
    public IReadOnlyList<string> CacheKeys { get; init; } = [];

    /// <summary>Full names of the models that are imported; empty when refused.</summary>
    public IReadOnlyList<string> ModelIds { get; init; } = [];

    /// <summary>The error code of a refusal (one of the constants of this record).</summary>
    public string? ErrorCode { get; init; }

    /// <summary>A message for the caller; never a secret.</summary>
    public string? Message { get; init; }

    /// <summary>
    ///     Details of a refusal as short texts: the refused service-managed models, the blockers of the upgrade guard, the
    ///     compile errors (at most 50).
    /// </summary>
    public IReadOnlyList<string> Details { get; init; } = [];

    /// <summary>An accepted answer.</summary>
    public static CkImportPreCheckResponse Accept(IReadOnlyList<string> cacheKeys, IReadOnlyList<string> modelIds) =>
        new() { Accepted = true, CacheKeys = cacheKeys, ModelIds = modelIds };

    /// <summary>A refusal.</summary>
    public static CkImportPreCheckResponse Refuse(string errorCode, string message,
        IReadOnlyList<string>? details = null) =>
        new() { Accepted = false, ErrorCode = errorCode, Message = message, Details = details ?? [] };
}
