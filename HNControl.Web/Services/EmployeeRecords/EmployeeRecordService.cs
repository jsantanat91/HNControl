using System.Security.Claims;
using HNControl.Web.Data;
using HNControl.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace HNControl.Web.Services.EmployeeRecords;

public sealed record EmployeeRecordPermissions(bool CanView, bool CanEdit, bool CanRevoke);
public sealed record EmployeeRecordVersion(Guid Id, int Version, string OriginalFileName, string ContentType, long FileBytes,
    EmployeeRecordDocumentStatus Status, DateTime UploadedAt, string UploadedBy, string Note, DateTime? VerifiedAt,
    string? VerifiedBy, DateTime? ReplacedAt, DateTime? RevokedAt, string? RevokedBy, string? RevocationReason);
public sealed record EmployeeRecordSlot(EmployeeRecordDocumentKind Kind, string Label, bool Required,
    EmployeeRecordVersion? Current, IReadOnlyList<EmployeeRecordVersion> History);
public sealed record EmployeeRecordActivity(EmployeeRecordDocumentKind Kind, int Version, EmployeeRecordEventKind Action,
    string ActorName, DateTime CreatedAt, string Note);
public sealed record EmployeeRecordView(string EmployeeId, string FullName, string EmployeeNumber, bool IsActive, bool HasPhoto,
    EmployeeRecordPermissions Permissions, IReadOnlyList<EmployeeRecordSlot> Checklist, IReadOnlyList<EmployeeRecordActivity> Activity);
public sealed record EmployeeRecordDownload(MemoryStream Content, string FileName, string ContentType);
public sealed class EmployeeRecordException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class EmployeeRecordService(ApplicationDbContext db, EmployeeRecordStorage storage, IActionAccessService actions,
    ILogger<EmployeeRecordService> logger)
{
    public const int NoteLimit = 500;
    public bool StorageConfigured => storage.IsConfigured;
    private DbSet<EmployeeRecordDocument> Documents => db.Set<EmployeeRecordDocument>();
    private DbSet<EmployeeRecordEvent> Events => db.Set<EmployeeRecordEvent>();
    private sealed record Actor(string UserId, string Name);

    public async Task<EmployeeRecordPermissions> GetPermissionsAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (user.Identity?.IsAuthenticated != true || !ValidUserId(user.FindFirstValue(ClaimTypes.NameIdentifier)))
            return new(false, false, false);
        if (AppRoles.IsGlobalAdmin(user)) return new(true, true, true);
        var allowed = await actions.GetAllowedActionsAsync(user);
        var view = allowed.Contains(AppActions.EmployeeRecordsView);
        return new(view, view && allowed.Contains(AppActions.EmployeeRecordsEdit), view && allowed.Contains(AppActions.EmployeeRecordsRevoke));
    }

    public async Task<EmployeeRecordView?> ReadAsync(ClaimsPrincipal user, string employeeId, CancellationToken ct)
    {
        var rights = await GetPermissionsAsync(user, ct);
        Authorize(rights.CanView);
        if (!ValidUserId(employeeId)) return null;
        var employee = await db.EmployeeProfiles.AsNoTracking().Where(p => p.UserId == employeeId)
            .Select(p => new { p.UserId, p.FullName, p.EmployeeNumber, p.IsActive, p.ProfilePhotoStoragePath }).SingleOrDefaultAsync(ct);
        if (employee == null) return null;

        var versions = await Documents.AsNoTracking().Where(x => x.EmployeeUserId == employeeId)
            .OrderByDescending(x => x.Version).ToListAsync(ct);
        var slots = Enum.GetValues<EmployeeRecordDocumentKind>().Select(kind =>
        {
            var records = versions.Where(v => v.Kind == kind).ToList();
            return new EmployeeRecordSlot(kind, EmployeeRecordCatalog.Name(kind), EmployeeRecordCatalog.Required(kind),
                records.Where(IsCurrent).Select(Version).SingleOrDefault(), records.Where(row => !IsCurrent(row)).Select(Version).ToList());
        }).ToList();
        var activity = await Events.AsNoTracking().Where(x => x.Document.EmployeeUserId == employeeId)
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Take(60)
            .Select(x => new EmployeeRecordActivity(x.Document.Kind, x.Document.Version, x.Action, x.ActorName, x.CreatedAt, x.Note))
            .ToListAsync(ct);
        return new(employee.UserId, employee.FullName ?? "Empleado", employee.EmployeeNumber ?? "", employee.IsActive,
            !string.IsNullOrWhiteSpace(employee.ProfilePhotoStoragePath), rights, slots, activity);
    }

    public async Task<Guid> UploadAsync(ClaimsPrincipal user, string employeeId, EmployeeRecordDocumentKind kind,
        Guid? expectedCurrentId, IFormFile? file, string? note, CancellationToken ct)
    {
        Authorize((await GetPermissionsAsync(user, ct)).CanEdit);
        if (!Enum.IsDefined(kind)) throw new EmployeeRecordException("Selecciona un tipo de documento del expediente.");
        note = Detail(note);
        if (file == null) throw new EmployeeRecordException("Adjunta el archivo que quieres guardar.");
        await RequireEmployeeAsync(employeeId, lockRecord: false, ct);
        MatchCurrent((await CurrentAsync(employeeId, kind, tracking: false, ct))?.Id, expectedCurrentId);
        var actor = await GetActorAsync(user, ct);
        var id = Guid.NewGuid();
        var saved = await storage.SaveAsync(id, file, ct);
        var commitAttempted = false;
        IDbContextTransaction? transaction = null;
        try
        {
            transaction = await db.Database.BeginTransactionAsync(ct);
            await RequireEmployeeAsync(employeeId, lockRecord: true, ct);
            var current = await CurrentAsync(employeeId, kind, tracking: true, ct);
            MatchCurrent(current?.Id, expectedCurrentId);
            var last = await Documents.Where(x => x.EmployeeUserId == employeeId && x.Kind == kind)
                .Select(x => (int?)x.Version).MaxAsync(ct) ?? 0;
            var now = DateTime.UtcNow;
            if (current != null)
            {
                current.ReplacedAt = now;
                current.WorkflowVersion++;
                // Retire the current document before inserting the new row under the filtered unique index.
                await db.SaveChangesAsync(ct);
            }
            var next = new EmployeeRecordDocument
            {
                Id = id, EmployeeUserId = employeeId, Kind = kind, Version = last + 1, BlobId = saved.BlobId,
                OriginalFileName = saved.Name, ContentType = saved.ContentType, FileBytes = saved.Bytes, Sha256 = saved.Sha256,
                Note = note, UploadedByUserId = actor.UserId, UploadedByName = actor.Name, UploadedAt = now
            };
            Documents.Add(next);
            Record(next.Id, EmployeeRecordEventKind.Uploaded, actor, now, note, current?.Id);
            if (current != null) Record(current.Id, EmployeeRecordEventKind.Replaced, actor, now, "", next.Id);
            await db.SaveChangesAsync(ct);
            commitAttempted = true;
            await transaction.CommitAsync(ct);
            return id;
        }
        catch (Exception ex)
        {
            db.ChangeTracker.Clear();
            // The private file may already be referenced if COMMIT succeeded before the connection reported an error.
            if (!commitAttempted && await ConfirmRollbackAsync(transaction, id))
            {
                try { await storage.DeleteUncommittedAsync(id, saved.BlobId, CancellationToken.None); }
                catch (EmployeeRecordStorageException cleanup)
                {
                    logger.LogWarning(cleanup, "No se pudo limpiar una carga de expediente sin registrar ({RecordId}).", id);
                }
            }
            if (ex is DbUpdateConcurrencyException)
                throw new EmployeeRecordException("El expediente cambió durante la carga. Actualiza la ficha y vuelve a intentarlo.", ex);
            throw;
        }
        finally
        {
            if (transaction != null) await transaction.DisposeAsync();
        }
    }

    public async Task VerifyAsync(ClaimsPrincipal user, string employeeId, Guid versionId, CancellationToken ct)
    {
        Authorize((await GetPermissionsAsync(user, ct)).CanEdit);
        var initial = await ReadVersionAsync(employeeId, versionId, ct) ?? throw new KeyNotFoundException();
        RequireCurrent(initial);
        if (initial.VerifiedAt != null) return;
        await using var verified = await storage.OpenVerifiedAsync(initial.Id, initial.BlobId, initial.OriginalFileName,
            initial.FileBytes, initial.Sha256, ct);
        var actor = await GetActorAsync(user, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await RequireEmployeeAsync(employeeId, lockRecord: true, ct);
        var document = await TrackedVersionAsync(employeeId, versionId, ct);
        RequireCurrent(document);
        if (document.VerifiedAt != null) return;
        var now = DateTime.UtcNow;
        document.VerifiedAt = now;
        document.VerifiedByUserId = actor.UserId;
        document.VerifiedByName = actor.Name;
        document.WorkflowVersion++;
        Record(versionId, EmployeeRecordEventKind.Verified, actor, now);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task RevokeAsync(ClaimsPrincipal user, string employeeId, Guid versionId, string? reason, CancellationToken ct)
    {
        Authorize((await GetPermissionsAsync(user, ct)).CanRevoke);
        reason = Detail(reason);
        if (reason.Length == 0) throw new EmployeeRecordException("Escribe el motivo para revocar esta versión.");
        var actor = await GetActorAsync(user, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await RequireEmployeeAsync(employeeId, lockRecord: true, ct);
        var document = await TrackedVersionAsync(employeeId, versionId, ct);
        if (document.RevokedAt != null) return;
        var now = DateTime.UtcNow;
        document.RevokedAt = now;
        document.RevokedByUserId = actor.UserId;
        document.RevokedByName = actor.Name;
        document.RevocationReason = reason;
        document.WorkflowVersion++;
        Record(versionId, EmployeeRecordEventKind.Revoked, actor, now, reason);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<EmployeeRecordDownload?> OpenAsync(ClaimsPrincipal user, string employeeId, Guid versionId, bool download, CancellationToken ct)
    {
        Authorize((await GetPermissionsAsync(user, ct)).CanView);
        var document = await ReadVersionAsync(employeeId, versionId, ct);
        if (document == null || document.RevokedAt.HasValue) return null;
        var actor = await GetActorAsync(user, ct);
        var content = await storage.OpenVerifiedAsync(document.Id, document.BlobId, document.OriginalFileName,
            document.FileBytes, document.Sha256, ct);
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await RequireEmployeeAsync(employeeId, lockRecord: true, ct);
            if (!await Documents.AnyAsync(x => x.Id == versionId && x.EmployeeUserId == employeeId && x.RevokedAt == null, ct))
            {
                await content.DisposeAsync();
                return null;
            }
            var action = download || document.ContentType == "application/pdf" ? EmployeeRecordEventKind.Downloaded : EmployeeRecordEventKind.Viewed;
            Record(versionId, action, actor, DateTime.UtcNow);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return new(content, document.OriginalFileName, document.ContentType);
        }
        catch
        {
            await content.DisposeAsync();
            throw;
        }
    }

    private async Task RequireEmployeeAsync(string id, bool lockRecord, CancellationToken ct)
    {
        if (!ValidUserId(id)) throw new KeyNotFoundException();
        var employees = lockRecord && db.Database.IsNpgsql()
            ? db.EmployeeProfiles.FromSqlInterpolated($"SELECT * FROM \"EmployeeProfiles\" WHERE \"UserId\"={id} FOR UPDATE")
            : db.EmployeeProfiles.Where(x => x.UserId == id);
        if (!await employees.AsNoTracking().Select(x => x.UserId).AnyAsync(ct)) throw new KeyNotFoundException();
    }

    private async Task<bool> ConfirmRollbackAsync(IDbContextTransaction? transaction, Guid recordId)
    {
        if (transaction == null) return true;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try
        {
            await transaction.RollbackAsync(deadline.Token);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "No se pudo confirmar la reversión del expediente ({RecordId}).", recordId);
            return false;
        }
    }

    private async Task<Actor> GetActorAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        var userId = user.FindFirstValue(ClaimTypes.NameIdentifier)!;
        var name = await db.EmployeeProfiles.AsNoTracking().Where(x => x.UserId == userId)
            .Select(x => x.FullName).SingleOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(name)) name = user.Identity?.Name ?? userId;
        return new(userId, name[..Math.Min(name.Length, 200)]);
    }

    private async Task<EmployeeRecordDocument?> CurrentAsync(string id, EmployeeRecordDocumentKind kind, bool tracking, CancellationToken ct)
    {
        var query = Documents.Where(x => x.EmployeeUserId == id && x.Kind == kind && x.ReplacedAt == null && x.RevokedAt == null);
        var row = await (tracking ? query : query.AsNoTracking()).SingleOrDefaultAsync(ct);
        if (tracking && row != null) await db.Entry(row).ReloadAsync(ct);
        return row;
    }

    private Task<EmployeeRecordDocument?> ReadVersionAsync(string id, Guid versionId, CancellationToken ct) =>
        Documents.AsNoTracking().SingleOrDefaultAsync(x => x.EmployeeUserId == id && x.Id == versionId, ct);

    private async Task<EmployeeRecordDocument> TrackedVersionAsync(string id, Guid versionId, CancellationToken ct)
    {
        var row = await Documents.SingleOrDefaultAsync(x => x.EmployeeUserId == id && x.Id == versionId, ct) ?? throw new KeyNotFoundException();
        await db.Entry(row).ReloadAsync(ct);
        return row;
    }

    private void Record(Guid id, EmployeeRecordEventKind action, Actor actor, DateTime now, string note = "", Guid? related = null) =>
        Events.Add(new EmployeeRecordEvent { Id = Guid.NewGuid(), DocumentId = id, Action = action, RelatedVersionId = related,
            ActorUserId = actor.UserId, ActorName = actor.Name, Note = note, CreatedAt = now });

    private static EmployeeRecordVersion Version(EmployeeRecordDocument row)
    {
        var status = row.RevokedAt.HasValue ? EmployeeRecordDocumentStatus.Revoked
            : row.ReplacedAt.HasValue ? EmployeeRecordDocumentStatus.Replaced
            : row.VerifiedAt.HasValue ? EmployeeRecordDocumentStatus.Verified : EmployeeRecordDocumentStatus.Uploaded;
        return new(row.Id, row.Version, row.OriginalFileName, row.ContentType, row.FileBytes, status, row.UploadedAt,
            row.UploadedByName, row.Note, row.VerifiedAt, row.VerifiedByName, row.ReplacedAt, row.RevokedAt, row.RevokedByName, row.RevocationReason);
    }

    private static void MatchCurrent(Guid? actual, Guid? expected)
    {
        if (actual != expected) throw new EmployeeRecordException("El documento vigente cambió. Actualiza la ficha antes de reemplazarlo.");
    }

    private static bool IsCurrent(EmployeeRecordDocument row) => row.ReplacedAt == null && row.RevokedAt == null;
    private static void RequireCurrent(EmployeeRecordDocument row)
    {
        if (!IsCurrent(row)) throw new EmployeeRecordException("Verifica solamente la versión vigente del documento.");
    }

    private static string Detail(string? value)
    {
        var text = value?.Trim() ?? "";
        if (text.Length > NoteLimit) throw new EmployeeRecordException($"Usa hasta {NoteLimit} caracteres en la nota o motivo.");
        return text;
    }

    private static bool ValidUserId(string? id) => !string.IsNullOrWhiteSpace(id) && id.Length <= 64;
    private static void Authorize(bool allowed) { if (!allowed) throw new UnauthorizedAccessException(); }
}
