using System.Security.Claims;
using System.Text.Json;
using EntregasApi.Data;
using EntregasApi.DTOs;
using EntregasApi.Models;
using EntregasApi.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace EntregasApi.Controllers;

/// <summary>
/// Editor de plantillas de etiquetas. Cada publicación permanece inmutable;
/// el borrador siempre es una versión aparte para no alterar reimpresiones.
/// </summary>
[ApiController]
[Route("api/label-templates")]
[Authorize(Policy = AuthorizationPolicies.Admin)]
[RequiresFeature(Feature.LabelPrinting)]
public sealed class LabelTemplatesController(
    AppDbContext db,
    LabelTemplateCatalogService templateCatalog,
    ILabelTemplateDesignValidator designValidator,
    ICloudinaryService cloudinary) : ControllerBase
{
    private const long MaxAssetBytes = 3L * 1024 * 1024;
    private static readonly HashSet<string> AllowedImageContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png", "image/jpeg", "image/jpg", "image/webp"
    };

    [HttpGet]
    public async Task<ActionResult<List<LabelTemplateSummaryDto>>> List(
        [FromQuery] string? kind = null,
        CancellationToken cancellationToken = default)
    {
        LabelTemplateKind? parsedKind = null;
        if (!string.IsNullOrWhiteSpace(kind))
        {
            if (!Enum.TryParse<LabelTemplateKind>(kind, ignoreCase: true, out var k) || !Enum.IsDefined(k))
            {
                return BadRequest(new { message = "El tipo de etiqueta no es válido." });
            }
            parsedKind = k;
        }

        var query = db.LabelTemplates
            .AsNoTracking()
            .Include(t => t.PublishedVersion)
            .Include(t => t.Versions)
            .Where(t => !t.IsArchived);

        if (parsedKind.HasValue)
        {
            query = query.Where(t => t.Kind == parsedKind.Value);
        }

        var list = await query
            .OrderByDescending(t => t.IsDefault)
            .ThenByDescending(t => t.UpdatedAt)
            .ToListAsync(cancellationToken);

        return Ok(list.Select(MapSummary).ToList());
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<LabelTemplateEditorDto>> GetById(Guid id, CancellationToken cancellationToken)
    {
        var template = await LoadTemplateAsync(id, cancellationToken);
        if (template is null)
        {
            return NotFound(new { message = "No encontramos esta plantilla." });
        }
        return Ok(MapTemplate(template));
    }

    [HttpPost]
    public async Task<ActionResult<LabelTemplateEditorDto>> Create(
        [FromBody] CreateLabelTemplateRequest request,
        CancellationToken cancellationToken)
    {
        var name = (request.Name ?? string.Empty).Trim();
        if (name.Length is < 2 or > 120)
        {
            return BadRequest(new { message = "El nombre de la plantilla debe tener entre 2 y 120 caracteres." });
        }
        if (!Enum.TryParse<LabelTemplateKind>(request.Kind, ignoreCase: true, out var parsedKind) || !Enum.IsDefined(parsedKind))
        {
            return BadRequest(new { message = "El tipo de etiqueta no es válido." });
        }
        if (!TryParseMediaSize(request.MediaSize, out var parsedMediaSize))
        {
            return BadRequest(new { message = "El formato de etiqueta no es válido." });
        }

        var nameExists = await db.LabelTemplates
            .AsNoTracking()
            .AnyAsync(t => !t.IsArchived && t.Name.ToLower() == name.ToLower(), cancellationToken);
        if (nameExists)
        {
            return Conflict(new { message = "Ya existe una plantilla con ese nombre. Elige otro nombre." });
        }

        string designJson;
        if (!string.IsNullOrWhiteSpace(request.DesignJson))
        {
            designJson = request.DesignJson;
        }
        else
        {
            if (parsedMediaSize == LabelMediaSize.Custom &&
                request.WidthMm.HasValue && request.HeightMm.HasValue &&
                !LabelTemplateProfilePolicy.IsValidCustomDimensions(request.WidthMm.Value, request.HeightMm.Value))
            {
                return BadRequest(new
                {
                    message = $"Las medidas personalizadas deben estar entre {LabelTemplateProfilePolicy.MinCustomWidthMm:0}×{LabelTemplateProfilePolicy.MinCustomHeightMm:0} mm y {LabelTemplateProfilePolicy.MaxCustomWidthMm:0}×{LabelTemplateProfilePolicy.MaxCustomHeightMm:0} mm."
                });
            }
            designJson = LabelTemplateDesignFactory.CreateDefaultDesign(parsedKind, parsedMediaSize, request.WidthMm, request.HeightMm);
        }

        var validation = designValidator.Validate(designJson, parsedKind, parsedMediaSize);
        if (!validation.IsValid)
        {
            return BadRequest(new { message = "El diseño inicial no es válido.", errors = validation.Errors, warnings = validation.Warnings });
        }
        var missingAssets = await GetMissingAssetIdsAsync(validation.AssetIds, cancellationToken);
        if (missingAssets.Count > 0)
        {
            return BadRequest(new { message = "La plantilla usa una imagen que ya no está disponible.", assetIds = missingAssets });
        }

        var now = DateTime.UtcNow;
        var userName = CurrentUserName();
        var published = new LabelTemplateVersion
        {
            VersionNumber = 1,
            Status = LabelTemplateVersionStatus.Published,
            DesignJson = designJson,
            Revision = 1,
            CreatedBy = userName,
            PublishedBy = userName,
            CreatedAt = now,
            PublishedAt = now
        };
        var draft = new LabelTemplateVersion
        {
            VersionNumber = 2,
            Status = LabelTemplateVersionStatus.Draft,
            DesignJson = designJson,
            Revision = 1,
            CreatedBy = userName,
            CreatedAt = now
        };

        var hasExistingDefault = await db.LabelTemplates
            .AsNoTracking()
            .AnyAsync(t => !t.IsArchived && t.Kind == parsedKind && t.MediaSize == parsedMediaSize && t.IsDefault, cancellationToken);
        var shouldBeDefault = request.SetAsDefault || !hasExistingDefault;

        if (shouldBeDefault && hasExistingDefault)
        {
            var prevDefaults = await db.LabelTemplates
                .Where(t => !t.IsArchived && t.Kind == parsedKind && t.MediaSize == parsedMediaSize && t.IsDefault)
                .ToListAsync(cancellationToken);
            foreach (var prev in prevDefaults)
            {
                prev.IsDefault = false;
                prev.UpdatedAt = now;
            }
            await db.SaveChangesAsync(cancellationToken);
        }

        var template = new LabelTemplate
        {
            Name = name,
            Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim()[..Math.Min(request.Description.Trim().Length, 400)],
            Kind = parsedKind,
            MediaSize = parsedMediaSize,
            IsDefault = shouldBeDefault,
            CreatedBy = userName,
            UpdatedBy = userName,
            CreatedAt = now,
            UpdatedAt = now,
            Versions = [published, draft]
        };
        db.LabelTemplates.Add(template);
        await db.SaveChangesAsync(cancellationToken);
        template.PublishedVersionId = published.Id;
        await db.SaveChangesAsync(cancellationToken);

        var loaded = await LoadTemplateAsync(template.Id, cancellationToken);
        return CreatedAtAction(nameof(GetById), new { id = template.Id }, MapTemplate(loaded!));
    }

    [HttpPut("{id:guid}/meta")]
    public async Task<ActionResult<LabelTemplateEditorDto>> UpdateMeta(
        Guid id,
        [FromBody] UpdateLabelTemplateMetaRequest request,
        CancellationToken cancellationToken)
    {
        var template = await LoadTemplateAsync(id, cancellationToken);
        if (template is null)
        {
            return NotFound(new { message = "No encontramos esta plantilla." });
        }
        var name = (request.Name ?? string.Empty).Trim();
        if (name.Length is < 2 or > 120)
        {
            return BadRequest(new { message = "El nombre de la plantilla debe tener entre 2 y 120 caracteres." });
        }
        var duplicate = await db.LabelTemplates
            .AsNoTracking()
            .AnyAsync(t => t.Id != id && !t.IsArchived && t.Name.ToLower() == name.ToLower(), cancellationToken);
        if (duplicate)
        {
            return Conflict(new { message = "Ya existe otra plantilla con ese nombre." });
        }

        template.Name = name;
        template.Description = string.IsNullOrWhiteSpace(request.Description)
            ? null
            : request.Description.Trim()[..Math.Min(request.Description.Trim().Length, 400)];
        template.UpdatedAt = DateTime.UtcNow;
        template.UpdatedBy = CurrentUserName();
        await db.SaveChangesAsync(cancellationToken);
        return Ok(MapTemplate(template));
    }

    [HttpPost("{id:guid}/set-default")]
    public async Task<ActionResult<LabelTemplateEditorDto>> SetAsDefault(Guid id, CancellationToken cancellationToken)
    {
        var template = await LoadTemplateAsync(id, cancellationToken);
        if (template is null)
        {
            return NotFound(new { message = "No encontramos esta plantilla." });
        }
        if (template.PublishedVersionId is null)
        {
            return Conflict(new { message = "Publica primero una versión antes de marcarla como predeterminada." });
        }

        var now = DateTime.UtcNow;
        var prevDefaults = await db.LabelTemplates
            .Where(t => t.Id != id && !t.IsArchived && t.Kind == template.Kind && t.MediaSize == template.MediaSize && t.IsDefault)
            .ToListAsync(cancellationToken);
        if (prevDefaults.Count > 0)
        {
            foreach (var prev in prevDefaults)
            {
                prev.IsDefault = false;
                prev.UpdatedAt = now;
            }
            await db.SaveChangesAsync(cancellationToken);
        }

        template.IsDefault = true;
        template.UpdatedAt = now;
        template.UpdatedBy = CurrentUserName();
        await db.SaveChangesAsync(cancellationToken);
        return Ok(MapTemplate(template));
    }

    [HttpPost("{id:guid}/restore/{versionId:guid}")]
    public async Task<ActionResult<LabelTemplateEditorDto>> RestoreVersion(
        Guid id,
        Guid versionId,
        CancellationToken cancellationToken)
    {
        var template = await LoadTemplateAsync(id, cancellationToken);
        if (template is null)
        {
            return NotFound(new { message = "No encontramos esta plantilla." });
        }
        var draft = GetDraft(template);
        var source = template.Versions.SingleOrDefault(v => v.Id == versionId);
        if (draft is null || source is null)
        {
            return NotFound(new { message = "No encontramos esa versión de la plantilla." });
        }

        draft.DesignJson = source.DesignJson;
        draft.Revision++;
        template.UpdatedAt = DateTime.UtcNow;
        template.UpdatedBy = CurrentUserName();
        await db.SaveChangesAsync(cancellationToken);
        return Ok(MapTemplate(template));
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Archive(Guid id, CancellationToken cancellationToken)
    {
        var template = await LoadTemplateAsync(id, cancellationToken);
        if (template is null)
        {
            return NotFound(new { message = "No encontramos esta plantilla." });
        }
        if (template.IsDefault)
        {
            return Conflict(new { message = "Marca otra plantilla como predeterminada antes de archivar ésta." });
        }

        template.IsArchived = true;
        template.ArchivedAt = DateTime.UtcNow;
        template.UpdatedAt = template.ArchivedAt.Value;
        template.UpdatedBy = CurrentUserName();
        await db.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    [HttpGet("default")]
    public async Task<ActionResult<LabelTemplateEditorDto>> GetDefault(
        [FromQuery] string kind,
        [FromQuery] string mediaSize,
        CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<LabelTemplateKind>(kind, ignoreCase: true, out var parsedKind) || !Enum.IsDefined(parsedKind))
        {
            return BadRequest(new { message = "El tipo de etiqueta no es válido." });
        }
        if (!TryParseMediaSize(mediaSize, out var parsedMediaSize))
        {
            return BadRequest(new { message = "El formato de etiqueta no es válido." });
        }

        var template = await templateCatalog.GetOrCreateDefaultTemplateAsync(
            parsedKind,
            parsedMediaSize,
            CurrentUserName(),
            cancellationToken);
        var loaded = await LoadTemplateAsync(template.Id, cancellationToken);
        return Ok(MapTemplate(loaded!));
    }

    [HttpGet("order-package/default")]
    public async Task<ActionResult<LabelTemplateEditorDto>> GetOrderPackageDefault(
        [FromQuery] string mediaSize,
        CancellationToken cancellationToken)
    {
        if (!TryParseMediaSize(mediaSize, out var parsedMediaSize))
        {
            return BadRequest(new { message = "El formato de etiqueta no es válido." });
        }

        var template = await templateCatalog.GetOrCreateDefaultOrderPackageTemplateAsync(
            parsedMediaSize,
            CurrentUserName(),
            cancellationToken);
        var loaded = await LoadTemplateAsync(template.Id, cancellationToken);
        return Ok(MapTemplate(loaded!));
    }

    [HttpPut("{id:guid}/draft")]
    public async Task<ActionResult<LabelTemplateEditorDto>> SaveDraft(
        Guid id,
        [FromBody] SaveLabelTemplateDraftRequest request,
        CancellationToken cancellationToken)
    {
        var template = await LoadTemplateAsync(id, cancellationToken);
        if (template is null)
        {
            return NotFound(new { message = "No encontramos esta plantilla." });
        }

        var draft = GetDraft(template);
        if (draft is null)
        {
            return Conflict(new { message = "La plantilla no tiene un borrador editable." });
        }
        if (request.ExpectedRevision != draft.Revision)
        {
            return Conflict(new
            {
                message = "La plantilla cambió en otro dispositivo. Recarga antes de guardar para no perder cambios.",
                revision = draft.Revision
            });
        }

        var validation = designValidator.Validate(request.DesignJson, template.Kind, template.MediaSize);
        if (!validation.IsValid)
        {
            return BadRequest(new { message = "Revisa los elementos de la etiqueta.", errors = validation.Errors, warnings = validation.Warnings });
        }
        var missingAssets = await GetMissingAssetIdsAsync(validation.AssetIds, cancellationToken);
        if (missingAssets.Count > 0)
        {
            return BadRequest(new { message = "La plantilla usa una imagen que ya no está disponible.", assetIds = missingAssets });
        }

        draft.DesignJson = request.DesignJson;
        draft.Revision++;
        template.UpdatedAt = DateTime.UtcNow;
        template.UpdatedBy = CurrentUserName();
        await db.SaveChangesAsync(cancellationToken);

        return Ok(MapTemplate(template));
    }

    [HttpPost("{id:guid}/publish")]
    public async Task<ActionResult<LabelTemplateEditorDto>> Publish(Guid id, CancellationToken cancellationToken)
    {
        var template = await LoadTemplateAsync(id, cancellationToken);
        if (template is null)
        {
            return NotFound(new { message = "No encontramos esta plantilla." });
        }
        var draft = GetDraft(template);
        if (draft is null)
        {
            return Conflict(new { message = "No hay cambios pendientes para publicar." });
        }

        var validation = designValidator.Validate(draft.DesignJson, template.Kind, template.MediaSize);
        if (!validation.IsValid)
        {
            return BadRequest(new { message = "La etiqueta no se puede publicar todavía.", errors = validation.Errors, warnings = validation.Warnings });
        }
        var missingAssets = await GetMissingAssetIdsAsync(validation.AssetIds, cancellationToken);
        if (missingAssets.Count > 0)
        {
            return BadRequest(new { message = "La etiqueta usa una imagen que ya no está disponible.", assetIds = missingAssets });
        }

        var now = DateTime.UtcNow;
        var currentPublished = template.Versions.SingleOrDefault(version => version.Id == template.PublishedVersionId);
        if (currentPublished is not null)
        {
            currentPublished.Status = LabelTemplateVersionStatus.Archived;
        }
        draft.Status = LabelTemplateVersionStatus.Published;
        draft.PublishedAt = now;
        draft.PublishedBy = CurrentUserName();
        template.PublishedVersionId = draft.Id;
        template.UpdatedAt = now;
        template.UpdatedBy = CurrentUserName();

        var nextDraft = new LabelTemplateVersion
        {
            LabelTemplateId = template.Id,
            VersionNumber = template.Versions.Max(version => version.VersionNumber) + 1,
            Status = LabelTemplateVersionStatus.Draft,
            DesignJson = draft.DesignJson,
            Revision = 1,
            CreatedBy = CurrentUserName(),
            CreatedAt = now
        };
        db.LabelTemplateVersions.Add(nextDraft);
        await db.SaveChangesAsync(cancellationToken);

        var updated = await LoadTemplateAsync(template.Id, cancellationToken);
        return Ok(MapTemplate(updated!));
    }

    [HttpPost("{id:guid}/draft/reset")]
    public async Task<ActionResult<LabelTemplateEditorDto>> ResetDraft(Guid id, CancellationToken cancellationToken)
    {
        var template = await LoadTemplateAsync(id, cancellationToken);
        if (template is null)
        {
            return NotFound(new { message = "No encontramos esta plantilla." });
        }
        var draft = GetDraft(template);
        var published = template.Versions.SingleOrDefault(version => version.Id == template.PublishedVersionId);
        if (draft is null || published is null)
        {
            return Conflict(new { message = "No podemos recuperar esta plantilla porque le falta una versión publicada o un borrador." });
        }

        draft.DesignJson = published.DesignJson;
        draft.Revision++;
        template.UpdatedAt = DateTime.UtcNow;
        template.UpdatedBy = CurrentUserName();
        await db.SaveChangesAsync(cancellationToken);
        return Ok(MapTemplate(template));
    }

    [HttpGet("assets")]
    public async Task<ActionResult<List<LabelAssetDto>>> GetAssets(CancellationToken cancellationToken)
    {
        var assets = await db.LabelAssets
            .AsNoTracking()
            .Where(asset => !asset.IsArchived)
            .OrderByDescending(asset => asset.UploadedAt)
            .Select(asset => new LabelAssetDto(asset.Id, asset.Name, asset.OriginalFileName, asset.ContentType, asset.Url, asset.SizeBytes, asset.UploadedAt))
            .ToListAsync(cancellationToken);
        return Ok(assets);
    }

    [HttpPost("assets")]
    [RequestSizeLimit(MaxAssetBytes)]
    public async Task<ActionResult<LabelAssetDto>> UploadAsset(
        IFormFile? file,
        [FromForm] string? name,
        CancellationToken cancellationToken)
    {
        if (file is null || file.Length == 0)
        {
            return BadRequest(new { message = "Elige una imagen para usar en la etiqueta." });
        }
        if (file.Length > MaxAssetBytes)
        {
            return BadRequest(new { message = "La imagen puede pesar hasta 3 MB." });
        }
        if (!AllowedImageContentTypes.Contains(file.ContentType))
        {
            return BadRequest(new { message = "Usa una imagen PNG, JPG o WEBP." });
        }
        var displayName = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(file.FileName) : name.Trim();
        if (displayName.Length is < 1 or > 120)
        {
            return BadRequest(new { message = "El nombre de la imagen debe tener entre 1 y 120 caracteres." });
        }
        if (file.FileName.Length > 260)
        {
            return BadRequest(new { message = "El nombre del archivo es demasiado largo." });
        }

        await using var stream = file.OpenReadStream();
        var url = await cloudinary.UploadAsync(stream, file.FileName, "labels");
        var asset = new LabelAsset
        {
            Name = displayName,
            OriginalFileName = file.FileName,
            ContentType = file.ContentType,
            Url = url,
            SizeBytes = file.Length,
            UploadedBy = CurrentUserName(),
            UploadedAt = DateTime.UtcNow
        };
        db.LabelAssets.Add(asset);
        await db.SaveChangesAsync(cancellationToken);
        return CreatedAtAction(nameof(GetAssets), new LabelAssetDto(asset.Id, asset.Name, asset.OriginalFileName, asset.ContentType, asset.Url, asset.SizeBytes, asset.UploadedAt));
    }

    [HttpDelete("assets/{id:guid}")]
    public async Task<IActionResult> ArchiveAsset(Guid id, CancellationToken cancellationToken)
    {
        var asset = await db.LabelAssets.SingleOrDefaultAsync(current => current.Id == id, cancellationToken);
        if (asset is null)
        {
            return NotFound(new { message = "No encontramos esta imagen." });
        }
        var usedByTemplate = await db.LabelTemplateVersions
            .AsNoTracking()
            .Where(version => version.Status != LabelTemplateVersionStatus.Archived)
            .AnyAsync(version => version.DesignJson.Contains(id.ToString()), cancellationToken);
        if (usedByTemplate)
        {
            return Conflict(new { message = "Esta imagen está en una plantilla activa. Retírala de la etiqueta antes de archivarla." });
        }

        asset.IsArchived = true;
        asset.ArchivedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    private async Task<LabelTemplate?> LoadTemplateAsync(Guid id, CancellationToken cancellationToken) => await db.LabelTemplates
        .Include(template => template.Versions)
        .SingleOrDefaultAsync(template => template.Id == id && !template.IsArchived, cancellationToken);

    private async Task<List<Guid>> GetMissingAssetIdsAsync(IEnumerable<Guid> assetIds, CancellationToken cancellationToken)
    {
        var requested = assetIds.Distinct().ToList();
        if (requested.Count == 0)
        {
            return [];
        }
        var existing = await db.LabelAssets
            .AsNoTracking()
            .Where(asset => requested.Contains(asset.Id) && !asset.IsArchived)
            .Select(asset => asset.Id)
            .ToListAsync(cancellationToken);
        return requested.Except(existing).ToList();
    }

    private static LabelTemplateVersion? GetDraft(LabelTemplate template) => template.Versions
        .Where(version => version.Status == LabelTemplateVersionStatus.Draft)
        .OrderByDescending(version => version.VersionNumber)
        .FirstOrDefault();

    private static LabelTemplateSummaryDto MapSummary(LabelTemplate template)
    {
        var draft = GetDraft(template);
        var activeJson = template.PublishedVersion?.DesignJson ?? draft?.DesignJson;
        var (widthMm, heightMm) = LabelTemplateProfilePolicy.ExtractCanvasDimensions(activeJson, template.MediaSize);
        return new(
            template.Id,
            template.Name,
            template.Description,
            template.Kind.ToString(),
            template.MediaSize.ToString(),
            widthMm,
            heightMm,
            template.IsDefault,
            template.PublishedVersionId,
            template.PublishedVersion?.VersionNumber,
            template.UpdatedAt);
    }

    private static LabelTemplateEditorDto MapTemplate(LabelTemplate template)
    {
        var draft = GetDraft(template) ?? throw new InvalidOperationException("La plantilla no tiene borrador.");
        var published = template.Versions.SingleOrDefault(version => version.Id == template.PublishedVersionId);
        return new(
            template.Id,
            template.Name,
            template.Description,
            template.Kind.ToString(),
            template.MediaSize.ToString(),
            template.IsDefault,
            published is null ? null : MapVersion(published),
            MapVersion(draft),
            template.Versions
                .OrderByDescending(version => version.VersionNumber)
                .Select(version => new LabelTemplateVersionHistoryDto(version.Id, version.VersionNumber, version.Status.ToString(), version.CreatedAt, version.PublishedAt))
                .ToList());
    }

    private static LabelTemplateVersionEditorDto MapVersion(LabelTemplateVersion version) => new(
        version.Id,
        version.VersionNumber,
        version.Status.ToString(),
        version.Revision,
        version.DesignJson,
        version.CreatedAt,
        version.PublishedAt);

    private string CurrentUserName() => User.FindFirstValue(ClaimTypes.Name) ?? "Vendedora";

    private static bool TryParseMediaSize(string? value, out LabelMediaSize mediaSize) =>
        Enum.TryParse(value, ignoreCase: true, out mediaSize) && Enum.IsDefined(mediaSize);
}
