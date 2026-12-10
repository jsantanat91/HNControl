using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using HNControl.Web.Data;
using HNControl.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Services.SecurityManagement;

public sealed class SgsiRegistryService(ApplicationDbContext db)
{
    public sealed record Actor(string Id, string Name);
    public sealed record EvidenceRevision(Guid RevisionId, Guid DocumentId, int Number, string Title, InternalDocumentLibrary Library);

    public async Task SaveScopeAsync(SgsiScopeForm input, Actor actor, CancellationToken ct)
    {
        Validate(input);
        var row = await db.Set<SgsiScope>().SingleOrDefaultAsync(x => x.Id == SgsiScope.RegistryId, ct);
        RequireRevision(row?.Revision ?? 0, input.Revision);
        if (row == null) db.Add(row = new());
        row.Title = Text(input.Title);
        row.Boundaries = Text(input.Boundaries);
        row.Interfaces = Text(input.Interfaces);
        row.Exclusions = Text(input.Exclusions);
        row.RiskCriteria = Text(input.RiskCriteria);
        row.ReviewOn = input.ReviewOn;
        if (db.Entry(row).State == EntityState.Unchanged) return;
        row.Revision++;
        row.UpdatedAt = DateTime.UtcNow;
        Record("scope", row.Id, "scope.saved", actor, row);
        await db.SaveChangesAsync(ct);
    }

    public async Task<Guid> SaveInventoryAsync(SgsiInventoryForm input, Actor actor, CancellationToken ct)
    {
        Validate(input);
        if (!Enum.IsDefined(input.Kind)) throw new InvalidOperationException("Selecciona Activo o Proveedor.");
        await RequireActiveOwnerAsync(input.OwnerUserId, ct);
        var row = input.Id is Guid id ? await RequiredAsync<SgsiInventoryEntry>(id, input.Revision, ct) : new();
        if (input.Id.HasValue && row.Kind != input.Kind)
            throw new InvalidOperationException("Conserva el tipo de un registro existente.");
        if (input.ProviderId is Guid provider)
        {
            if (input.Kind != SgsiInventoryKind.Activo || provider == row.Id ||
                !await db.Set<SgsiInventoryEntry>().AnyAsync(x => x.Id == provider && x.Kind == SgsiInventoryKind.Proveedor &&
                    (x.Active || x.Id == row.ProviderId), ct))
                throw new InvalidOperationException("Selecciona un proveedor válido del inventario.");
        }
        if (!input.Id.HasValue) db.Add(row);
        row.Kind = input.Kind;
        row.Name = Text(input.Name);
        row.Category = Text(input.Category);
        row.LocationOrService = Text(input.LocationOrService);
        row.Notes = Text(input.Notes);
        row.OwnerUserId = Text(input.OwnerUserId);
        row.ProviderId = input.ProviderId;
        row.Active = input.Active;
        row.ReviewOn = input.ReviewOn;
        if (db.Entry(row).State == EntityState.Unchanged) return row.Id;
        row.Revision++;
        row.UpdatedAt = DateTime.UtcNow;
        Record("inventory", row.Id, "inventory.saved", actor, row);
        await db.SaveChangesAsync(ct);
        return row.Id;
    }

    public async Task<Guid> SaveRiskAsync(SgsiRiskForm input, Actor actor, CancellationToken ct)
    {
        Validate(input);
        if (!Enum.IsDefined(input.Treatment)) throw new InvalidOperationException("Selecciona un tratamiento válido.");
        if (input.Treatment != SgsiTreatment.Pending && Text(input.TreatmentPlan).Length == 0)
            throw new InvalidOperationException("Describe el plan de tratamiento o el motivo de retención.");
        if (input.ResidualImpact.HasValue != input.ResidualLikelihood.HasValue)
            throw new InvalidOperationException("Captura impacto y probabilidad residuales juntos.");
        await RequireActiveOwnerAsync(input.OwnerUserId, ct);
        var row = input.Id is Guid id ? await RequiredAsync<SgsiRisk>(id, input.Revision, ct) : new();
        if (input.InventoryId is Guid inventoryId && !await db.Set<SgsiInventoryEntry>().AnyAsync(
            x => x.Id == inventoryId && (x.Active || x.Id == row.InventoryId), ct))
            throw new InvalidOperationException("Selecciona un activo o proveedor válido.");
        if (!input.Id.HasValue) db.Add(row);
        row.Title = Text(input.Title);
        row.Scenario = Text(input.Scenario);
        row.InventoryId = input.InventoryId;
        row.OwnerUserId = Text(input.OwnerUserId);
        row.Impact = input.Impact!.Value;
        row.Likelihood = input.Likelihood!.Value;
        row.Treatment = input.Treatment;
        row.TreatmentPlan = Text(input.TreatmentPlan);
        row.ResidualImpact = input.ResidualImpact;
        row.ResidualLikelihood = input.ResidualLikelihood;
        row.ReviewOn = input.ReviewOn;
        if (db.Entry(row).State == EntityState.Unchanged) return row.Id;
        row.UpdatedAt = DateTime.UtcNow;
        row.Revision++;
        Record("risk", row.Id, "risk.saved", actor, row);
        await db.SaveChangesAsync(ct);
        return row.Id;
    }

    public async Task AcceptRiskAsync(Guid id, int revision, string? justification, bool confirm, Actor actor, CancellationToken ct)
    {
        justification = Text(justification);
        if (!confirm || justification.Length is < 1 or > 2000)
            throw new InvalidOperationException("Confirma la decisión y escribe el motivo de aceptación.");
        var risk = await RequiredAsync<SgsiRisk>(id, revision, ct);
        if (risk.Treatment == SgsiTreatment.Pending || string.IsNullOrWhiteSpace(risk.TreatmentPlan) || !risk.ResidualScore.HasValue)
            throw new InvalidOperationException("Completa el tratamiento y la evaluación residual antes de aceptar este riesgo.");
        await RequireActiveOwnerAsync(risk.OwnerUserId, ct);
        if (await db.Set<SgsiRiskAcceptance>().AnyAsync(x => x.RiskId == id && x.RiskRevision == revision, ct))
            throw new InvalidOperationException("Esta revisión ya tiene una aceptación registrada.");
        var controls = await (from link in db.Set<SgsiRiskControl>().AsNoTracking()
            join control in db.Set<SgsiControl>().AsNoTracking() on link.ControlId equals control.Id
            where link.RiskId == id orderby control.Code
            select new { control.Id, control.Revision, control.Code, control.Applicability, control.Implementation, control.Verification }).ToListAsync(ct);
        var scope = await db.Set<SgsiScope>().AsNoTracking().Where(s => s.Id == SgsiScope.RegistryId)
            .Select(s => new { s.Id, s.Revision, s.RiskCriteria }).SingleOrDefaultAsync(ct);
        var inventory = risk.InventoryId == null ? null : await db.Set<SgsiInventoryEntry>().AsNoTracking().Where(x => x.Id == risk.InventoryId)
            .Select(x => new { x.Id, x.Revision, x.Name, x.Kind, x.ProviderId }).SingleOrDefaultAsync(ct);
        var now = DateTime.UtcNow;
        db.Add(new SgsiRiskAcceptance
        {
            RiskId = risk.Id, RiskRevision = risk.Revision, AcceptedByUserId = actor.Id, AcceptedByName = actor.Name,
            AcceptedAt = now, Justification = justification,
            SnapshotJson = JsonSerializer.Serialize(new { Risk = risk, Scope = scope, Inventory = inventory, Controls = controls })
        });
        // Keep the decision and its expected risk revision in the same write transaction.
        risk.LastAcceptedAt = now;
        db.Entry(risk).Property(x => x.LastAcceptedAt).IsModified = true;
        Record("risk", risk.Id, "risk.accepted", actor, new { risk.Revision, risk.ResidualScore, Justification = justification });
        await db.SaveChangesAsync(ct);
    }

    public async Task<Guid> SaveControlAsync(SgsiControlForm input, Actor actor, CancellationToken ct)
    {
        Validate(input);
        if (!Enum.IsDefined(input.Applicability) || !Enum.IsDefined(input.Implementation))
            throw new InvalidOperationException("Selecciona valores válidos de aplicabilidad e implantación.");
        if (input.Applicability != SgsiApplicability.Pending && Text(input.Justification).Length == 0)
            throw new InvalidOperationException("Describe la justificación de aplicabilidad o exclusión.");
        var implantation = input.Applicability == SgsiApplicability.Applies ? input.Implementation : SgsiImplementation.Pending;
        if (implantation == SgsiImplementation.Implemented && Text(input.ImplementationNotes).Length == 0)
            throw new InvalidOperationException("Describe cómo quedó implantado el control.");
        if (input.Applicability == SgsiApplicability.Applies || Text(input.OwnerUserId).Length > 0)
            await RequireActiveOwnerAsync(input.OwnerUserId, ct);
        var row = input.Id is Guid id ? await RequiredAsync<SgsiControl>(id, input.Revision, ct) : new();
        var code = Text(input.Code).ToUpperInvariant();
        if (code.Length > 80 || code.Any(char.IsControl)) throw new InvalidOperationException("La clave del control no es válida.");
        if (await db.Set<SgsiControl>().AnyAsync(x => x.Code == code && x.Id != row.Id, ct))
            throw new InvalidOperationException("Ya existe un control con esa clave.");
        if (!input.Id.HasValue) db.Add(row);
        row.Code = code;
        row.Name = Text(input.Name);
        row.Justification = Text(input.Justification);
        row.Applicability = input.Applicability;
        row.Implementation = implantation;
        row.OwnerUserId = Text(input.OwnerUserId);
        row.ImplementationNotes = Text(input.ImplementationNotes);
        if (db.Entry(row).State == EntityState.Unchanged) return row.Id;
        ClearVerification(row);
        Touch(row);
        Record("control", row.Id, "control.saved", actor, row);
        await InvalidateLinkedRisksAsync(row.Id, actor, ct);
        await db.SaveChangesAsync(ct);
        return row.Id;
    }

    public async Task VerifyControlAsync(Guid id, int revision, SgsiVerification outcome, string? notes, Actor actor, CancellationToken ct)
    {
        notes = Text(notes);
        if (outcome is not (SgsiVerification.Passed or SgsiVerification.Findings) || notes.Length is < 1 or > 2000)
            throw new InvalidOperationException("Indica el resultado y describe la verificación realizada.");
        var control = await RequiredAsync<SgsiControl>(id, revision, ct);
        if (control.Applicability != SgsiApplicability.Applies || control.Implementation != SgsiImplementation.Implemented)
            throw new InvalidOperationException("Registra primero la implantación del control aplicable.");
        control.Verification = outcome;
        control.VerificationNotes = notes;
        control.VerifiedByUserId = actor.Id;
        control.VerifiedByName = actor.Name;
        control.VerifiedAt = DateTime.UtcNow;
        Touch(control);
        var evidence = await db.Set<SgsiControlEvidence>().Where(x => x.ControlId == id)
            .Select(x => x.RevisionId).OrderBy(x => x).ToListAsync(ct);
        Record("control", control.Id, "control.verified", actor, new { Control = control, EvidenceRevisions = evidence });
        await InvalidateLinkedRisksAsync(id, actor, ct);
        await db.SaveChangesAsync(ct);
    }

    public async Task ChangeRiskControlAsync(Guid riskId, int revision, Guid controlId, bool remove, Actor actor, CancellationToken ct)
    {
        var risk = await RequiredAsync<SgsiRisk>(riskId, revision, ct);
        var link = await db.Set<SgsiRiskControl>().FindAsync(new object[] { riskId, controlId }, ct);
        if (remove && link == null || !remove && link != null) return;
        if (remove) db.Remove(link!);
        else
        {
            if (!await db.Set<SgsiControl>().AnyAsync(x => x.Id == controlId, ct))
                throw new InvalidOperationException("Selecciona un control existente.");
            db.Add(new SgsiRiskControl { RiskId = riskId, ControlId = controlId });
        }
        Touch(risk);
        Record("risk", risk.Id, remove ? "risk.control.unlinked" : "risk.control.linked", actor, new { risk.Revision, ControlId = controlId });
        await db.SaveChangesAsync(ct);
    }

    public async Task ChangeEvidenceAsync(Guid controlId, int revision, Guid revisionId, string? purpose, bool remove,
        Func<InternalDocumentLibrary, bool> canView, Actor actor, CancellationToken ct)
    {
        var control = await RequiredAsync<SgsiControl>(controlId, revision, ct);
        var library = await PublishedEvidence().Where(x => x.Id == revisionId)
            .Select(x => (InternalDocumentLibrary?)x.Document.Library).SingleOrDefaultAsync(ct);
        if (!library.HasValue || !canView(library.Value))
            throw new InvalidOperationException("La revisión publicada no está disponible en tu biblioteca documental.");
        var link = await db.Set<SgsiControlEvidence>().FindAsync(new object[] { controlId, revisionId }, ct);
        if (remove && link == null || !remove && link != null) return;
        if (remove) db.Remove(link!);
        else
        {
            purpose = Text(purpose);
            if (purpose.Length > 400) throw new InvalidOperationException("La referencia de evidencia admite hasta 400 caracteres.");
            db.Add(new SgsiControlEvidence { ControlId = controlId, RevisionId = revisionId, Purpose = purpose, LinkedAt = DateTime.UtcNow });
        }
        ClearVerification(control);
        Touch(control);
        Record("control", control.Id, remove ? "control.evidence.unlinked" : "control.evidence.linked", actor,
            new { control.Revision, RevisionId = revisionId });
        await InvalidateLinkedRisksAsync(controlId, actor, ct);
        await db.SaveChangesAsync(ct);
    }

    public IQueryable<InternalDocumentRevision> PublishedEvidence() => db.Set<InternalDocumentRevision>().AsNoTracking()
        .Where(x => x.PublishedAt != null && x.State == InternalDocumentState.Published && x.Document != null);

    private async Task InvalidateLinkedRisksAsync(Guid controlId, Actor actor, CancellationToken ct)
    {
        var linked = await db.Set<SgsiRisk>().Where(r => db.Set<SgsiRiskControl>().Any(l => l.RiskId == r.Id && l.ControlId == controlId)).ToListAsync(ct);
        foreach (var risk in linked)
        {
            Touch(risk);
            Record("risk", risk.Id, "risk.control.updated", actor, new { risk.Revision, ControlId = controlId });
        }
    }

    private async Task<T> RequiredAsync<T>(Guid id, int revision, CancellationToken ct) where T : class, ISgsiRevisioned
    {
        var row = await db.Set<T>().FindAsync(new object[] { id }, ct) ?? throw new InvalidOperationException("El registro ya no está disponible.");
        RequireRevision(row.Revision, revision);
        return row;
    }

    private static void RequireRevision(int actual, int expected)
    {
        if (expected != actual) throw new InvalidOperationException("El registro cambió. Vuelve a cargarlo antes de guardar.");
    }

    private async Task RequireActiveOwnerAsync(string? owner, CancellationToken ct)
    {
        owner = Text(owner);
        if (owner.Length == 0 || !await db.EmployeeProfiles.AnyAsync(x => x.UserId == owner && x.IsActive, ct))
            throw new InvalidOperationException("Selecciona a una persona activa como responsable.");
    }

    private static void Validate(object input)
    {
        if (!Validator.TryValidateObject(input, new ValidationContext(input), new List<ValidationResult>(), true))
            throw new InvalidOperationException("Revisa los campos obligatorios y los límites indicados.");
    }

    private void Record(string entity, Guid id, string action, Actor actor, object snapshot) => db.Add(new SgsiRegistryEvent
    {
        EntityType = entity, EntityId = id, Action = action, ActorUserId = actor.Id, ActorName = actor.Name,
        CreatedAt = DateTime.UtcNow, SnapshotJson = JsonSerializer.Serialize(snapshot)
    });

    private static void Touch(SgsiControl row) { row.Revision++; row.UpdatedAt = DateTime.UtcNow; }
    private static void Touch(SgsiRisk row) { row.Revision++; row.UpdatedAt = DateTime.UtcNow; }
    private static string Text(string? value) => value?.Trim() ?? "";

    private static void ClearVerification(SgsiControl row)
    {
        row.Verification = SgsiVerification.Pending;
        row.VerificationNotes = "";
        row.VerifiedByUserId = "";
        row.VerifiedByName = "";
        row.VerifiedAt = null;
    }
}
