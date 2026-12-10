using System.Security.Claims;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using HNControl.Web.Services.InternalDocuments;
using HNControl.Web.Services.SecurityManagement;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RegistryPage = HNControl.Web.Pages.SecurityManagement.IndexModel;

internal static class SgsiRegistryTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var ct = CancellationToken.None;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        var service = new SgsiRegistryService(db);
        var reviewer = new SgsiRegistryService.Actor("sgsi-review", "Revisora SGSI");
        var owner = new EmployeeProfile { UserId = "sgsi-owner", FullName = "Responsable SGSI", IsActive = true };
        db.Add(owner);
        var general = new InternalDocument { Id = Guid.NewGuid(), Library = InternalDocumentLibrary.General };
        var restricted = new InternalDocument { Id = Guid.NewGuid(), Library = InternalDocumentLibrary.Hr };
        InternalDocumentRevision Revision(InternalDocument document, int version, string title, bool publish) => new()
        {
            Id = Guid.NewGuid(), Number = version, Title = title, Document = document, Kind = InternalDocumentKind.Evidence,
            State = publish ? InternalDocumentState.Published : InternalDocumentState.Draft,
            PublishedAt = publish ? DateTime.UtcNow : null
        };
        var published = Revision(general, 1, "Prueba publicada", true);
        var draft = Revision(general, 2, "Versión en borrador", false);
        var hr = Revision(restricted, 1, "Prueba reservada", true);
        db.AddRange(published, draft, hr);
        await db.SaveChangesAsync(ct);

        async Task<bool> Rejected(Func<Task> call)
        {
            try { await call(); return false; }
            catch (InvalidOperationException) { return true; }
        }

        var scope = new SgsiScopeForm { Title = "Operación NOC", Boundaries = "Atención y monitoreo", RiskCriteria = "Criterios acordados internamente" };
        await service.SaveScopeAsync(scope, reviewer, ct);
        check(await Rejected(() => service.SaveScopeAsync(scope, reviewer, ct)) &&
            await db.Set<SgsiRegistryEvent>().CountAsync(x => x.Action == "scope.saved", ct) == 1, "El alcance registra una revisión y rechaza guardado obsoleto.");
        var vendor = await service.SaveInventoryAsync(new()
        {
            Kind = SgsiInventoryKind.Proveedor, Name = "Proveedor de ejemplo", Category = "Conectividad", OwnerUserId = owner.UserId
        }, reviewer, ct);
        var asset = await service.SaveInventoryAsync(new()
        {
            Kind = SgsiInventoryKind.Activo, Name = "Acceso de ejemplo", Category = "Acceso de red", OwnerUserId = owner.UserId, ProviderId = vendor
        }, reviewer, ct);
        check((await db.Set<SgsiInventoryEntry>().FindAsync(new object[] { asset }, ct))?.ProviderId == vendor &&
            await Rejected(() => service.SaveInventoryAsync(new()
            {
                Kind = SgsiInventoryKind.Activo, Name = "Activo inválido", Category = "Acceso", OwnerUserId = owner.UserId, ProviderId = asset
            }, reviewer, ct)), "El activo conserva su proveedor y se rechaza una dependencia de tipo incorrecto.");

        var riskDraft = new SgsiRiskForm { Title = "Pérdida de acceso", Scenario = "Interrupción de monitoreo", OwnerUserId = owner.UserId, InventoryId = asset, Impact = 4, Likelihood = 3 };
        var unassessed = new SgsiRiskForm { Title = riskDraft.Title, Scenario = riskDraft.Scenario, OwnerUserId = owner.UserId };
        check(await Rejected(() => service.SaveRiskAsync(unassessed, reviewer, ct)), "El riesgo inicial exige una evaluación explícita de ambos factores.");
        var riskId = await service.SaveRiskAsync(riskDraft, reviewer, ct);
        var risk = (await db.Set<SgsiRisk>().FindAsync(new object[] { riskId }, ct))!;
        check(await Rejected(() => service.AcceptRiskAsync(riskId, risk.Revision, "Prueba", true, reviewer, ct)), "La aceptación requiere tratamiento y evaluación residual.");
        riskDraft = SgsiRiskForm.From(risk);
        riskDraft.Treatment = SgsiTreatment.Reduce;
        riskDraft.TreatmentPlan = "Documentar y verificar los mecanismos aprobados de continuidad.";
        riskDraft.ResidualImpact = 2;
        check(await Rejected(() => service.SaveRiskAsync(riskDraft, reviewer, ct)), "Cada evaluación residual requiere sus dos factores.");
        riskDraft.ResidualLikelihood = 2;
        await service.SaveRiskAsync(riskDraft, reviewer, ct);

        var controlDraft = new SgsiControlForm
        {
            Code = "hn-prueba-01", Name = "Prueba de continuidad", Justification = "Aplica a los servicios incluidos",
            Applicability = SgsiApplicability.Applies, OwnerUserId = owner.UserId, Implementation = SgsiImplementation.InProgress
        };
        var controlId = await service.SaveControlAsync(controlDraft, reviewer, ct);
        var control = (await db.Set<SgsiControl>().FindAsync(new object[] { controlId }, ct))!;
        check(await Rejected(() => service.VerifyControlAsync(controlId, control.Revision, SgsiVerification.Passed, "Verificación", reviewer, ct)),
            "La verificación requiere implantación previa.");
        await service.ChangeRiskControlAsync(riskId, risk.Revision, controlId, false, reviewer, ct);
        var acceptedRevision = risk.Revision;
        check(await Rejected(() => service.AcceptRiskAsync(riskId, acceptedRevision, "Se revisó el residual", false, reviewer, ct)), "La aceptación exige confirmación expresa.");
        await service.AcceptRiskAsync(riskId, acceptedRevision, "Se revisó el residual", true, reviewer, ct);
        var decision = await db.Set<SgsiRiskAcceptance>().SingleAsync(ct);
        check(decision.AcceptedByUserId == reviewer.Id && decision.RiskRevision == acceptedRevision &&
            decision.SnapshotJson.Contains("HN-PRUEBA-01", StringComparison.Ordinal) && risk.InherentScore == 12 && risk.ResidualScore == 4 &&
            await Rejected(() => service.AcceptRiskAsync(riskId, acceptedRevision, "Duplicado", true, reviewer, ct)),
            "La aceptación conserva factores, controles, persona y revisión, e impide duplicados.");
        await service.SaveRiskAsync(SgsiRiskForm.From(risk), reviewer, ct);
        check(risk.Revision == acceptedRevision, "Guardar los mismos datos conserva la aceptación vigente.");

        controlDraft = SgsiControlForm.From(control);
        controlDraft.Implementation = SgsiImplementation.Implemented;
        controlDraft.ImplementationNotes = "Prueba de operación documentada.";
        await service.SaveControlAsync(controlDraft, reviewer, ct);
        check(risk.Revision > acceptedRevision && await db.Set<SgsiRiskAcceptance>().AnyAsync(x => x.RiskRevision == acceptedRevision, ct) &&
            await Rejected(() => service.AcceptRiskAsync(riskId, acceptedRevision, "Versión anterior", true, reviewer, ct)),
            "Un cambio en un control asociado conserva la aceptación histórica y requiere revisión.");

        check(await Rejected(() => service.ChangeEvidenceAsync(controlId, control.Revision, draft.Id, null, false, _ => true, reviewer, ct)) &&
            await Rejected(() => service.ChangeEvidenceAsync(controlId, control.Revision, hr.Id, null, false, x => x == InternalDocumentLibrary.General, reviewer, ct)),
            "La vinculación exige una revisión publicada y acceso a la biblioteca.");
        await service.ChangeEvidenceAsync(controlId, control.Revision, published.Id, "Acta de prueba", false, _ => true, reviewer, ct);
        await service.ChangeEvidenceAsync(controlId, control.Revision, hr.Id, "Referencia reservada", false, _ => true, reviewer, ct);
        await service.VerifyControlAsync(controlId, control.Revision, SgsiVerification.Passed, "Prueba reproducida y acta cotejada", reviewer, ct);
        check(control.VerifiedAt.HasValue && control.VerifiedByUserId == reviewer.Id && control.Verification == SgsiVerification.Passed,
            "La verificación registra decisión, persona y fecha.");
        var readOnly = new Actions(AppActions.SecurityManagementView, InternalDocumentAccess.Permission(InternalDocumentLibrary.General, "View"));
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "lector"), new Claim(ClaimTypes.Role, AppRoles.Employee) }, "test"))
        };
        var page = new RegistryPage(db, readOnly, new InternalDocumentAccess(readOnly), service) { PageContext = new PageContext { HttpContext = http } };
        check(await page.OnGetAsync("soa", controlId, false, ct) is PageResult && page.Evidence.Single().RevisionId == published.Id && page.EvidenceOptions.Count == 0,
            "La vista conserva el enlace exacto publicado y oculta evidencia de otras bibliotecas.");
        check(await page.OnPostAcceptRiskAsync(riskId, risk.Revision, "No autorizado", true, ct) is ForbidResult,
            "El acceso de lectura no concede aceptación de riesgos.");
        await service.ChangeEvidenceAsync(controlId, control.Revision, published.Id, null, true, _ => true, reviewer, ct);
        check(control.Verification == SgsiVerification.Pending && control.VerifiedAt == null &&
            await db.Set<SgsiRegistryEvent>().AnyAsync(x => x.EntityId == controlId && x.Action == "control.verified", ct),
            "Cambiar evidencia solicita verificación nueva y conserva la anterior en bitácora.");
    }

    private sealed class Actions(params string[] allowed) : IActionAccessService
    {
        public Task<HashSet<string>> GetAllowedActionsAsync(ClaimsPrincipal user) => Task.FromResult(allowed.ToHashSet());
        public Task<bool> HasActionAsync(ClaimsPrincipal user, string actionKey) => Task.FromResult(allowed.Contains(actionKey));
    }
}
