using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using HNControl.Web.Data;
using HNControl.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Services.InternalDocuments;

public sealed class InternalDocumentInput
{
    public InternalDocumentLibrary Library { get; set; }
    public InternalDocumentKind Kind { get; set; }
    [Required(ErrorMessage = "Escribe el título."), StringLength(180)]
    public string Title { get; set; } = "";
    [StringLength(360)] public string? Tags { get; set; }
    [Required(ErrorMessage = "Selecciona al propietario."), StringLength(256)]
    public string OwnerUserId { get; set; } = "";
    [StringLength(1000)] public string? ChangeNote { get; set; }
    public int WorkflowVersion { get; set; }
}

public enum InternalDocumentListMode { Published = 1, Workflow, Archived }
public sealed record InternalDocumentReference(Guid DocumentId, Guid RevisionId, string Title, int Number, InternalDocumentLibrary Library);
public sealed record InternalDocumentListItem(Guid DocumentId, Guid RevisionId, string Title, InternalDocumentLibrary Library,
    InternalDocumentKind Kind, string Tags, string Owner, int Number, InternalDocumentState State, DateTime UpdatedAt);
public sealed record InternalDocumentList(IReadOnlyList<InternalDocumentListItem> Items, int Page, int Pages, int Total);
public sealed record InternalDocumentActivity(InternalDocumentEventKind Kind, int RevisionNumber, string ActorName, string Note, DateTime CreatedAt);
public sealed record InternalDocumentDetail(InternalDocument Document, InternalDocumentRevision Selected,
    InternalDocumentRevision? Latest, IReadOnlyList<InternalDocumentReference> PublishedHistory,
    IReadOnlyList<InternalDocumentActivity> Events, bool CanEdit, bool CanApprove);

public sealed class InternalDocumentWorkflow(ApplicationDbContext db, InternalDocumentAccess access, InternalDocumentStorage storage)
{
    private const int PageSize = 12;
    private DbSet<InternalDocument> Documents => db.Set<InternalDocument>();
    private DbSet<InternalDocumentRevision> Revisions => db.Set<InternalDocumentRevision>();
    private DbSet<InternalDocumentEvent> Events => db.Set<InternalDocumentEvent>();

    public async Task<InternalDocumentList> ListAsync(InternalDocumentPermissions rights, InternalDocumentLibrary? library,
        InternalDocumentListMode mode, string? search, InternalDocumentKind? kind, int page, CancellationToken ct)
    {
        var readable = rights.Libraries;
        var editorial = readable.Where(rights.CanReview).ToArray();
        var query = Revisions.AsNoTracking().Where(x => readable.Contains(x.Document.Library));
        query = mode switch
        {
            InternalDocumentListMode.Workflow => query.Where(x => x.Document.ArchivedAt == null
                && editorial.Contains(x.Document.Library) && x.Number == x.Document.RevisionNumber && x.State != InternalDocumentState.Published),
            InternalDocumentListMode.Archived => query.Where(x => x.Document.ArchivedAt != null
                && (x.Number == x.Document.PublishedRevisionNumber || (x.Document.PublishedRevisionNumber == null
                    && x.Number == x.Document.RevisionNumber && editorial.Contains(x.Document.Library)))),
            _ => query.Where(x => x.Document.ArchivedAt == null && x.Number == x.Document.PublishedRevisionNumber)
        };
        if (library.HasValue) query = query.Where(x => x.Document.Library == library);
        if (kind.HasValue) query = query.Where(x => x.Kind == kind);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var keyword = search.Trim().ToLowerInvariant();
            query = query.Where(x => x.Title.ToLower().Contains(keyword) || x.Tags.ToLower().Contains(keyword));
        }
        var total = await query.CountAsync(ct);
        var pages = Math.Max(1, (total + PageSize - 1) / PageSize);
        page = Math.Clamp(page, 1, pages);
        var rows = await query.OrderByDescending(x => x.PublishedAt ?? x.CreatedAt).ThenBy(x => x.Id)
            .Skip((page - 1) * PageSize).Take(PageSize)
            .Select(x => new InternalDocumentListItem(x.DocumentId, x.Id, x.Title, x.Document.Library, x.Kind,
                x.Tags, x.OwnerName, x.Number, x.State, x.PublishedAt ?? x.CreatedAt)).ToListAsync(ct);
        return new(rows, page, pages, total);
    }

    public async Task<IReadOnlyList<InternalDocumentReference>> ListPublishedReferencesAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        var accessible = (await access.ForAsync(user, ct)).Libraries;
        return await Revisions.AsNoTracking().Where(x => accessible.Contains(x.Document.Library)
            && x.Number == x.Document.PublishedRevisionNumber && x.PublishedAt != null && x.Document.ArchivedAt == null)
            .OrderBy(x => x.Title).ThenBy(x => x.Id).Take(100)
            .Select(x => new InternalDocumentReference(x.DocumentId, x.Id, x.Title, x.Number, x.Document.Library)).ToListAsync(ct);
    }

    public async Task<InternalDocumentReference?> FindPublishedReferenceAsync(ClaimsPrincipal user, Guid revisionId, CancellationToken ct)
    {
        var accessible = (await access.ForAsync(user, ct)).Libraries;
        return await Revisions.AsNoTracking().Where(x => x.Id == revisionId && x.PublishedAt != null && accessible.Contains(x.Document.Library))
            .Select(x => new InternalDocumentReference(x.DocumentId, x.Id, x.Title, x.Number, x.Document.Library)).SingleOrDefaultAsync(ct);
    }

    public async Task<InternalDocumentDetail?> DetailAsync(ClaimsPrincipal user, Guid id, Guid? revisionId, CancellationToken ct)
    {
        var rights = await access.ForAsync(user, ct);
        var doc = await Documents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (doc is null || !rights.CanView(doc.Library)) return null;
        var canReview = rights.CanReview(doc.Library);
        var visible = Revisions.AsNoTracking().Where(x => x.DocumentId == id && (canReview || x.PublishedAt != null));
        var selected = revisionId.HasValue
            ? await visible.SingleOrDefaultAsync(x => x.Id == revisionId, ct)
            : await visible.SingleOrDefaultAsync(x => x.Number == (doc.PublishedRevisionNumber ?? doc.RevisionNumber), ct);
        if (selected is null) return null;
        var latest = canReview ? await visible.SingleAsync(x => x.Number == doc.RevisionNumber, ct) : null;
        var history = await visible.Where(x => x.PublishedAt != null).OrderByDescending(x => x.Number)
            .Select(x => new InternalDocumentReference(x.DocumentId, x.Id, x.Title, x.Number, doc.Library)).ToListAsync(ct);
        var audit = canReview
            ? await Events.AsNoTracking().Where(x => x.DocumentId == id).OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
                .Take(60).Select(x => new InternalDocumentActivity(x.Kind, x.Revision.Number, x.ActorName, x.Note, x.CreatedAt)).ToListAsync(ct)
            : [];
        return new(doc, selected, latest, history, audit, rights.CanEdit(doc.Library), rights.CanApprove(doc.Library));
    }

    public async Task<InternalDocumentReference> SaveAsync(ClaimsPrincipal user, Guid? id, InternalDocumentInput input,
        IFormFile? file, CancellationToken ct)
    {
        var rights = await access.ForAsync(user, ct);
        var doc = id.HasValue
            ? await Documents.SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException()
            : new InternalDocument { Id = Guid.NewGuid(), Library = input.Library, CreatedAt = DateTime.UtcNow };
        Authorize(rights.CanEdit(doc.Library));
        if (input.Library != doc.Library)
            throw new InternalDocumentException("La biblioteca se selecciona al registrar el documento.");

        var title = (input.Title ?? "").Trim();
        var tags = string.Join(", ", (input.Tags ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase));
        var note = (input.ChangeNote ?? "").Trim();
        if (title.Length is < 1 or > 180 || tags.Length > 360 || note.Length > 1000 || !Enum.IsDefined(input.Kind))
            throw new InternalDocumentException("Revisa el título, el tipo, las etiquetas y la nota de cambios.");
        var owner = await db.EmployeeProfiles.AsNoTracking().Where(x => x.UserId == input.OwnerUserId && x.IsActive)
            .Select(x => new { x.UserId, x.FullName }).SingleOrDefaultAsync(ct);
        if (owner is null)
            throw new InternalDocumentException("Selecciona una persona activa como propietaria.");

        InternalDocumentRevision? previous = null;
        if (id.HasValue)
        {
            RequireCurrent(doc, input.WorkflowVersion);
            previous = await CurrentAsync(doc, ct);
            if (previous.State == InternalDocumentState.InReview)
                throw new InternalDocumentException("Esta revisión está en aprobación. Devuélvela a borrador para preparar otra.");
        }
        if (previous is null && file is null)
            throw new InternalDocumentException("Adjunta el archivo del documento.");

        var saved = file is not null
            ? await storage.SaveAsync(doc.Library, doc.Id, file, ct)
            : new InternalDocumentStorage.StoredFile(previous!.BlobId, previous.FileName, previous.FileBytes, previous.Sha256);
        var now = DateTime.UtcNow;
        var revision = new InternalDocumentRevision
        {
            Id = Guid.NewGuid(), Document = doc, Number = doc.RevisionNumber + 1, Title = title, Kind = input.Kind, Tags = tags,
            OwnerUserId = owner.UserId, OwnerName = owner.FullName, ChangeNote = note, BlobId = saved.BlobId,
            FileName = saved.Name, FileBytes = saved.Bytes, Sha256 = saved.Sha256, State = InternalDocumentState.Draft, CreatedAt = now
        };
        doc.RevisionNumber = revision.Number;
        doc.WorkflowVersion++;
        doc.UpdatedAt = now;
        Revisions.Add(revision);
        Record(user, doc, revision, id.HasValue ? InternalDocumentEventKind.Revised : InternalDocumentEventKind.Created, note, now);
        await SaveChangesAsync(ct);
        return new(doc.Id, revision.Id, title, revision.Number, doc.Library);
    }

    public async Task TransitionAsync(ClaimsPrincipal user, Guid id, Guid revisionId, int version,
        InternalDocumentEventKind action, string? reason, CancellationToken ct)
    {
        var rights = await access.ForAsync(user, ct);
        var document = await Documents.SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException();
        Authorize(action == InternalDocumentEventKind.Submitted ? rights.CanEdit(document.Library) : rights.CanApprove(document.Library));
        var restoring = action == InternalDocumentEventKind.Restored;
        RequireCurrent(document, version, restoring);
        var revisionNumber = restoring
            ? document.PublishedRevisionNumber ?? document.RevisionNumber
            : document.RevisionNumber;
        var revision = await Revisions.SingleAsync(x => x.DocumentId == id && x.Number == revisionNumber, ct);
        if (revision.Id != revisionId)
            throw new InternalDocumentException("La revisión cambió. Abre la versión actual antes de continuar.");
        var note = (reason ?? "").Trim();
        if (note.Length > 1000) throw new InternalDocumentException("La nota admite hasta 1000 caracteres.");
        var now = DateTime.UtcNow;
        switch (action)
        {
            case InternalDocumentEventKind.Submitted when revision.State == InternalDocumentState.Draft:
                revision.State = InternalDocumentState.InReview;
                break;
            case InternalDocumentEventKind.Returned when revision.State == InternalDocumentState.InReview:
                revision.State = InternalDocumentState.Draft;
                break;
            case InternalDocumentEventKind.Published when revision.State == InternalDocumentState.InReview:
                now = await PublishAsync(document, revision, ct);
                break;
            case InternalDocumentEventKind.Archived:
                document.ArchivedAt = now;
                break;
            case InternalDocumentEventKind.Restored:
                if (document.PublishedRevisionNumber is null)
                {
                    now = await PublishAsync(document, revision, ct);
                    Record(user, document, revision, InternalDocumentEventKind.Published, note, now);
                }
                else
                {
                    await using (await storage.ReadVerifiedAsync(document.Library, revision, ct)) { }
                    now = DateTime.UtcNow;
                }
                document.ArchivedAt = null;
                break;
            default:
                throw new InternalDocumentException("Esta acción no corresponde al estado actual de la revisión.");
        }
        document.WorkflowVersion++;
        document.UpdatedAt = now;
        Record(user, document, revision, action, note, now);
        await SaveChangesAsync(ct);
    }

    private async Task<DateTime> PublishAsync(InternalDocument document, InternalDocumentRevision revision, CancellationToken ct)
    {
        await using (await storage.ReadVerifiedAsync(document.Library, revision, ct)) { }
        var now = DateTime.UtcNow;
        revision.State = InternalDocumentState.Published;
        revision.PublishedAt = now;
        document.PublishedRevisionNumber = revision.Number;
        return now;
    }

    public async Task<(Stream File, string Name)> DownloadAsync(ClaimsPrincipal user, Guid id, Guid revisionId, CancellationToken ct)
    {
        var rights = await access.ForAsync(user, ct);
        var revision = await Revisions.AsNoTracking().Include(x => x.Document)
            .SingleOrDefaultAsync(x => x.Id == revisionId && x.DocumentId == id, ct) ?? throw new KeyNotFoundException();
        Authorize(rights.CanView(revision.Document.Library) &&
            (revision.PublishedAt.HasValue || rights.CanReview(revision.Document.Library)));
        var stream = await storage.ReadVerifiedAsync(revision.Document.Library, revision, ct);
        try
        {
            Record(user, revision.Document, revision, InternalDocumentEventKind.Downloaded, "", DateTime.UtcNow);
            await SaveChangesAsync(ct);
            return (stream, revision.FileName);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    private Task<InternalDocumentRevision> CurrentAsync(InternalDocument doc, CancellationToken ct) =>
        Revisions.SingleAsync(x => x.DocumentId == doc.Id && x.Number == doc.RevisionNumber, ct);

    private static void RequireCurrent(InternalDocument doc, int version, bool restoring = false)
    {
        if (doc.WorkflowVersion != version)
            throw new InternalDocumentException("El expediente cambió. Actualiza la ficha antes de continuar.");
        if (doc.ArchivedAt.HasValue != restoring)
            throw new InternalDocumentException(restoring ? "El documento ya está activo." : "El documento está archivado.");
    }

    private void Record(ClaimsPrincipal user, InternalDocument doc, InternalDocumentRevision revision, InternalDocumentEventKind action,
        string note, DateTime now)
    {
        var actorId = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";
        var actorName = user.Identity?.Name ?? actorId;
        Events.Add(new()
        {
            Id = Guid.NewGuid(), DocumentId = doc.Id, RevisionId = revision.Id, Kind = action,
            ActorUserId = actorId[..Math.Min(actorId.Length, 256)], ActorName = actorName[..Math.Min(actorName.Length, 256)],
            CreatedAt = now, Note = note
        });
    }

    private async Task SaveChangesAsync(CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException ex)
        {
            throw new InternalDocumentException("El expediente cambió. Actualiza la ficha antes de continuar.", ex);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException
            { SqlState: Npgsql.PostgresErrorCodes.CheckViolation, ConstraintName: "InternalDocumentEvents_Kind_check" })
        {
            throw new InternalDocumentException(
                "No se guardó el cambio. Pide al administrador que actualice la base de Documentos internos con el script 20261210_internal_documents.sql.", ex);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException
            { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_InternalDocumentRevisions_DocumentId_Number" })
        {
            throw new InternalDocumentException("Otra persona preparó una revisión. Actualiza la ficha.", ex);
        }
    }

    private static void Authorize(bool allowed)
    {
        if (!allowed) throw new UnauthorizedAccessException();
    }
}
