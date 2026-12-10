using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services.InternalDocuments;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Services.SecurityManagement;

public sealed record SgsiOperationAccess(bool View, bool Edit, bool Approve, bool Incidents)
{
    public bool Allows(SgsiOperationKind kind) => View && (kind != SgsiOperationKind.Incident || Incidents);
}

public sealed class SgsiOperationInput
{
    public SgsiOperationKind Kind { get; set; }
    [Required, MaxLength(160)] public string Title { get; set; } = "";
    [Required, MaxLength(3000)] public string Description { get; set; } = "";
    [Required, MaxLength(64)] public string OwnerId { get; set; } = "";
    [Required] public DateOnly? DueOn { get; set; }
    public Guid? RelatedOperationId { get; set; }
    public Guid? ClientId { get; set; }
    public long? SupportTicketId { get; set; }
    public int SupportPage { get; set; } = 1;
    public Guid? EvidenceRevisionId { get; set; }
    public SgsiOperationDetails Details { get; set; } = new();
}

public enum SgsiOperationResultCode { Saved, Invalid, Forbidden, NotFound, Conflict }
public sealed record SgsiOperationResult(SgsiOperationResultCode Code, string Message, Guid? Id = null);

public sealed class SgsiOperationsService(ApplicationDbContext db, IActionAccessService actions, SupportTicketsApi support,
    InternalDocumentWorkflow documents)
{
    public async Task<SgsiOperationAccess> AccessAsync(ClaimsPrincipal user)
    {
        if (user.Identity?.IsAuthenticated != true) return new(false, false, false, false);
        if (AppRoles.IsGlobalAdmin(user)) return new(true, true, true, true);
        if (!await actions.HasActionAsync(user, AppActions.SecurityManagementView)) return new(false, false, false, false);
        return new(true, await actions.HasActionAsync(user, AppActions.SecurityManagementEdit),
            await actions.HasActionAsync(user, AppActions.SecurityManagementApprove),
            await actions.HasActionAsync(user, AppActions.SecurityManagementIncidents));
    }

    private IQueryable<SgsiOperation> Scoped(SgsiOperationAccess access) => db.Set<SgsiOperation>().Where(x => access.View
        && (access.Incidents || (x.Kind != SgsiOperationKind.Incident && !db.Set<SgsiOperation>()
            .Any(source => source.Id == x.RelatedOperationId && source.Kind == SgsiOperationKind.Incident))));

    public IQueryable<SgsiOperation> Visible(SgsiOperationAccess access) => Scoped(access).AsNoTracking();

    public async Task<SgsiOperationResult> SaveAsync(Guid? id, Guid requestId, int revision, SgsiOperationInput input,
        ClaimsPrincipal user, CancellationToken ct)
    {
        var access = await AccessAsync(user);
        if (!access.Edit || !access.Allows(input.Kind)) return Denied();
        var actorId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(actorId)) return Denied();

        if (id == null && requestId == Guid.Empty) return Invalid("Recarga el formulario antes de crear el expediente.");
        var key = id ?? requestId;
        var operation = await Scoped(access).SingleOrDefaultAsync(x => x.Id == key, ct);
        if (id.HasValue && operation == null) return NotFound();
        if (operation != null)
        {
            if (id == null) return await ExistingCreationAsync(operation, input.Kind, actorId, ct);
            if (operation.Kind != input.Kind) return Invalid("El tipo del expediente se asigna al crearlo.");
            if (operation.Revision != revision || operation.Status != SgsiOperationStatus.Open) return Conflict();
        }

        if (!Enum.IsDefined(input.Kind) || !Valid(input) || input.DueOn is null || input.DueOn == DateOnly.MinValue
            || string.IsNullOrWhiteSpace(input.Title) || string.IsNullOrWhiteSpace(input.Description))
            return Invalid("Revisa el título, la descripción, el responsable y la fecha límite.");
        var owner = await db.EmployeeProfiles.AsNoTracking()
            .Where(x => x.UserId == input.OwnerId && x.IsActive).Select(x => new { x.FullName, x.Email }).SingleOrDefaultAsync(ct);
        if (owner == null) return Invalid("Selecciona a una persona activa como responsable.");
        if (input.Details == null || !Valid(input.Details)) return Invalid("Revisa las longitudes de los datos del expediente.");
        var details = Normalize(input.Kind, input.Details);
        if (input.Kind == SgsiOperationKind.Continuity
            && new[] { details.RpoTarget, details.RtoTarget, details.RpoActual, details.RtoActual }.Any(x => x < 0))
            return Invalid("Los objetivos y mediciones de continuidad se capturan en minutos a partir de cero.");

        Guid? related = input.Kind == SgsiOperationKind.CorrectiveAction ? input.RelatedOperationId : null;
        if (operation?.RelatedOperationId is { } originalSource && originalSource != related)
            return Invalid("El expediente de origen queda vinculado para conservar su historial y sus permisos.");
        if (related.HasValue && related != operation?.RelatedOperationId
            && !await Visible(access).AnyAsync(x => x.Id == related && x.Kind != SgsiOperationKind.CorrectiveAction, ct))
            return Invalid("El expediente de origen no está disponible.");
        var evidenceRevisionId = input.EvidenceRevisionId;
        if (operation?.EvidenceRevisionId is { } priorEvidence && evidenceRevisionId != priorEvidence
            && await documents.FindPublishedReferenceAsync(user, priorEvidence, ct) is null)
        {
            if (evidenceRevisionId.HasValue) return Invalid("Se necesita acceso a la evidencia interna vinculada para reemplazarla.");
            evidenceRevisionId = priorEvidence;
        }
        if (input.EvidenceRevisionId is { } evidence
            && await documents.FindPublishedReferenceAsync(user, evidence, ct) is null)
            return Invalid("Selecciona una revisión publicada a la que tengas acceso.");

        string? clientLabel = null;
        string? folio = null;
        if (input.Kind == SgsiOperationKind.Incident)
        {
            if (input.ClientId is { } clientId)
            {
                var client = await db.Clients.AsNoTracking().Where(x => x.Id == clientId && !x.IsTemporaryLead)
                    .Select(x => new { x.Name, x.ClientCode }).SingleOrDefaultAsync(ct);
                if (client == null) return Invalid("El cliente del expediente no está disponible.");
                clientLabel = LevantamientoSurveyService.Clip(string.IsNullOrWhiteSpace(client.ClientCode)
                    ? client.Name : $"{client.ClientCode} · {client.Name}", 250);
                if (input.SupportTicketId is { } supportId)
                {
                    if (supportId <= 0 || input.SupportPage is < 1 or > 100000) return Invalid("Selecciona un folio de HN Support válido.");
                    if (operation?.ClientId == clientId && operation.SupportTicketId == supportId)
                        folio = operation.SupportFolio;
                    else
                    {
                        try
                        {
                            var tickets = await support.ListAsync(clientId, input.SupportPage, null, ct);
                            folio = tickets.Tickets.FirstOrDefault(x => x.Id == supportId)?.Number;
                        }
                        catch (SupportTicketsException ex) { return Invalid(ex.Message); }
                    }
                    if (folio is not { Length: > 0 and <= 32 })
                        return Invalid("El folio ya no está en la página verificada de ese cliente. Selecciónalo de nuevo.");
                }
            }
            else if (input.SupportTicketId.HasValue) return Invalid("Selecciona el cliente antes de vincular su folio.");
        }

        var now = DateTime.UtcNow;
        var created = operation == null;
        operation ??= new SgsiOperation { Id = key, Kind = input.Kind, CreatedAt = now };
        if (!created) operation.Revision++;
        operation.Title = input.Title.Trim();
        operation.Description = input.Description.Trim();
        operation.OwnerId = input.OwnerId;
        operation.Owner = LevantamientoSurveyService.Clip(owner.FullName ?? owner.Email ?? input.OwnerId, 200);
        operation.DueOn = input.DueOn.Value;
        operation.RelatedOperationId = related;
        operation.ClientId = input.Kind == SgsiOperationKind.Incident ? input.ClientId : null;
        operation.ClientLabel = clientLabel;
        operation.SupportTicketId = folio != null ? input.SupportTicketId : null;
        operation.SupportFolio = folio;
        operation.EvidenceRevisionId = evidenceRevisionId;
        operation.DetailsJson = JsonSerializer.Serialize(details);
        operation.UpdatedAt = now;
        if (created) db.Add(operation);
        AddEvent(operation, created ? "created" : "updated", actorId, user, null, now);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            if (created && await Visible(access).SingleOrDefaultAsync(x => x.Id == key, ct) is { } persisted)
                return await ExistingCreationAsync(persisted, input.Kind, actorId, ct);
            return Conflict();
        }
        return new(SgsiOperationResultCode.Saved, "Expediente guardado.", operation.Id);
    }

    public async Task<SgsiOperationResult> TransitionAsync(Guid id, int revision, string transition, string? note,
        SgsiOperationOutcome? outcome, ClaimsPrincipal user, CancellationToken ct)
    {
        var access = await AccessAsync(user);
        var actorId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!access.View || string.IsNullOrWhiteSpace(actorId) || (transition == "submit" ? !access.Edit : !access.Approve))
            return Denied();
        var operation = await Scoped(access).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (operation == null) return NotFound();
        if (operation.Revision != revision) return Conflict();
        var comment = note?.Trim();
        if (comment?.Length > 2000 || (transition != "submit" && string.IsNullOrWhiteSpace(comment)))
            return Invalid("Registra la decisión o evidencia en hasta 2,000 caracteres.");
        if ((transition is "approve" or "close") && operation.EvidenceRevisionId.HasValue
            && await documents.FindPublishedReferenceAsync(user, operation.EvidenceRevisionId.Value, ct) is null)
            return Invalid("Se necesita acceso a la evidencia interna vinculada para validar el expediente.");

        var now = DateTime.UtcNow;
        switch (transition)
        {
            case "submit" when operation.Status == SgsiOperationStatus.Open:
                if (ReadyError(operation) is { } invalid) return Invalid(invalid);
                operation.Status = SgsiOperationStatus.InReview;
                break;
            case "approve" when operation.Kind == SgsiOperationKind.ProductionChange && operation.Status == SgsiOperationStatus.InReview:
                operation.Status = SgsiOperationStatus.Approved;
                operation.ApprovedAt = now;
                break;
            case "return" when operation.Status == SgsiOperationStatus.InReview:
                operation.Status = SgsiOperationStatus.Open;
                break;
            case "close" when operation.Kind == SgsiOperationKind.ProductionChange
                    ? operation.Status == SgsiOperationStatus.Approved : operation.Status == SgsiOperationStatus.InReview:
                if (!outcome.HasValue || !Enum.IsDefined(outcome.Value)
                    || (outcome == SgsiOperationOutcome.Reverted && operation.Kind != SgsiOperationKind.ProductionChange))
                    return Invalid("Selecciona el resultado del cierre.");
                operation.Status = SgsiOperationStatus.Closed;
                operation.Outcome = outcome;
                operation.ClosureEvidence = comment;
                operation.ClosedAt = now;
                break;
            default:
                return Invalid("Esa acción no está disponible en el estado actual del expediente.");
        }
        operation.Revision++;
        operation.UpdatedAt = now;
        AddEvent(operation, transition, actorId, user, comment, now);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { return Conflict(); }
        return new(SgsiOperationResultCode.Saved, "Estado del expediente actualizado.", operation.Id);
    }

    private async Task<SgsiOperationResult> ExistingCreationAsync(SgsiOperation operation, SgsiOperationKind kind,
        string actorId, CancellationToken ct) => operation.Kind == kind && await db.Set<SgsiOperationEvent>().AsNoTracking()
        .AnyAsync(e => e.OperationId == operation.Id && e.Revision == 1 && e.ActorId == actorId && e.Action == "created", ct)
            ? new(SgsiOperationResultCode.Saved, "Expediente guardado.", operation.Id)
            : Invalid("Recarga el formulario para iniciar otro expediente.");

    private void AddEvent(SgsiOperation operation, string transition, string actorId, ClaimsPrincipal user, string? note, DateTime now) =>
        db.Add(new SgsiOperationEvent
        {
            Id = Guid.NewGuid(), OperationId = operation.Id, Revision = operation.Revision, Action = transition,
            ActorId = actorId, Actor = LevantamientoSurveyService.Clip(user.Identity?.Name ?? actorId, 200), Note = note, OccurredAt = now
        });

    private static bool Valid(object input) => Validator.TryValidateObject(input, new ValidationContext(input), null, validateAllProperties: true);
    private static SgsiOperationResult Invalid(string message) => new(SgsiOperationResultCode.Invalid, message);
    private static SgsiOperationResult NotFound() => new(SgsiOperationResultCode.NotFound, "El expediente no está disponible.");
    private static SgsiOperationResult Denied() => new(SgsiOperationResultCode.Forbidden, "No tienes permiso para realizar esta acción.");
    private static SgsiOperationResult Conflict() => new(SgsiOperationResultCode.Conflict, "Cambió la versión del expediente. Recarga y revisa el estado.");

    private static SgsiOperationDetails Normalize(SgsiOperationKind kind, SgsiOperationDetails fields)
    {
        static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        var details = new SgsiOperationDetails { EventOn = fields.EventOn };
        switch (kind)
        {
            case SgsiOperationKind.Incident:
                details.Severity = Clean(fields.Severity);
                details.Impact = Clean(fields.Impact);
                details.Containment = Clean(fields.Containment);
                break;
            case SgsiOperationKind.ProductionChange:
                details.Release = Clean(fields.Release);
                details.Commit = Clean(fields.Commit);
                details.Tests = Clean(fields.Tests);
                details.Rollback = Clean(fields.Rollback);
                break;
            case SgsiOperationKind.Continuity:
                details.RpoTarget = fields.RpoTarget;
                details.RtoTarget = fields.RtoTarget;
                details.RpoActual = fields.RpoActual;
                details.RtoActual = fields.RtoActual;
                details.Findings = Clean(fields.Findings);
                break;
            case SgsiOperationKind.AccessReview:
                details.AccessMode = fields.AccessMode;
                details.AccessSubject = Clean(fields.AccessSubject);
                details.ControlAccess = fields.ControlAccess;
                details.SupportAccess = fields.SupportAccess;
                details.NextcloudAccess = fields.NextcloudAccess;
                details.OpenProjectAccess = fields.OpenProjectAccess;
                details.TokenAccess = fields.TokenAccess;
                details.Findings = Clean(fields.Findings);
                break;
            default:
                details.Findings = Clean(fields.Findings);
                details.ActionPlan = Clean(fields.ActionPlan);
                break;
        }
        return details;
    }

    private static string? ReadyError(SgsiOperation operation)
    {
        var data = operation.ReadDetails();
        bool EventRecorded() => data.EventOn is { } on && on != DateOnly.MinValue && on <= DateOnly.FromDateTime(AppTime.Today);
        return operation.Kind switch
        {
            SgsiOperationKind.Incident when !EventRecorded() || data.Severity is not ("Baja" or "Media" or "Alta" or "Crítica")
                || data.Impact == null || data.Containment == null => "Completa la fecha de detección, gravedad, impacto y contención.",
            SgsiOperationKind.ProductionChange when data.Release == null || data.Commit == null
                || !Regex.IsMatch(data.Commit, @"\A[0-9a-fA-F]{7,64}\z") || data.Tests == null || data.Rollback == null =>
                    "Registra versión, commit hexadecimal, pruebas y plan de reversión.",
            SgsiOperationKind.Continuity when !EventRecorded() || data.RpoTarget is null || data.RtoTarget is null
                || data.RpoActual is null || data.RtoActual is null || data.Findings == null =>
                    "Registra fecha, objetivos RPO/RTO, mediciones reales y evidencia del ejercicio.",
            SgsiOperationKind.AccessReview when !EventRecorded() || !ValidAccessReview(data) =>
                "Registra fecha, persona o alcance, evidencia y un resultado para cada sistema y sus tokens.",
            SgsiOperationKind.InternalAudit or SgsiOperationKind.ManagementReview when !EventRecorded() || data.Findings == null =>
                "Registra la fecha del ejercicio y sus resultados o acuerdos.",
            SgsiOperationKind.CorrectiveAction when data.Findings == null || data.ActionPlan == null =>
                "Registra la causa y el plan de corrección.",
            _ => null
        };
    }

    private static bool ValidAccessReview(SgsiOperationDetails details)
    {
        if (details.AccessMode is not (SgsiAccessReviewMode.Periodic or SgsiAccessReviewMode.Offboarding)
            || details.AccessSubject == null || details.Findings == null) return false;
        var checks = new[] { details.ControlAccess, details.SupportAccess, details.NextcloudAccess, details.OpenProjectAccess, details.TokenAccess };
        return checks.All(result => result is SgsiAccessCheck.Revoked or SgsiAccessCheck.NotApplicable
            || (details.AccessMode == SgsiAccessReviewMode.Periodic && result == SgsiAccessCheck.Reviewed));
    }
}
