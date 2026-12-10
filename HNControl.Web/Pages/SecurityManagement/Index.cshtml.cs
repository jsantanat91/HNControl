using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Security.Claims;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using HNControl.Web.Services.InternalDocuments;
using HNControl.Web.Services.SecurityManagement;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Pages.SecurityManagement;

[Authorize(Policy = "EmployeeOnly")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class IndexModel(ApplicationDbContext db, IActionAccessService actions, InternalDocumentAccess documents,
    SgsiRegistryService registry) : PageModel
{
    public string Tab { get; private set; } = "alcance";
    public Guid? SelectedId { get; private set; }
    public bool Editing { get; private set; }
    public bool CanEdit { get; private set; }
    public bool CanAcceptRisk { get; private set; }
    [TempData] public string? Notice { get; set; }
    public string? Error { get; private set; }
    public SgsiScopeForm ScopeForm { get; private set; } = new();
    public SgsiInventoryForm InventoryForm { get; private set; } = new();
    public SgsiRiskForm RiskForm { get; private set; } = new();
    public SgsiControlForm ControlForm { get; private set; } = new();
    public List<EmployeeOption> Employees { get; private set; } = [];
    public List<SgsiInventoryEntry> Inventory { get; private set; } = [];
    public List<SgsiRisk> Risks { get; private set; } = [];
    public List<SgsiControl> Controls { get; private set; } = [];
    public List<SgsiRiskAcceptance> Acceptances { get; private set; } = [];
    public Dictionary<Guid, int> AcceptedRevisions { get; private set; } = [];
    public List<SgsiRegistryEvent> Events { get; private set; } = [];
    public List<SgsiControl> LinkedControls { get; private set; } = [];
    public List<SgsiRisk> LinkedRisks { get; private set; } = [];
    public List<SgsiRegistryService.EvidenceRevision> EvidenceOptions { get; private set; } = [];
    public List<EvidenceLink> Evidence { get; private set; } = [];
    public sealed record EmployeeOption(string Id, string Name, bool Active);
    public sealed record EvidenceLink(Guid RevisionId, Guid DocumentId, int Number, string Title, string Purpose);

    public SgsiRisk? SelectedRisk => Risks.FirstOrDefault(x => x.Id == SelectedId);
    public SgsiControl? SelectedControl => Controls.FirstOrDefault(x => x.Id == SelectedId);
    public SgsiInventoryEntry? SelectedInventory => Inventory.FirstOrDefault(x => x.Id == SelectedId);
    public string Owner(string id) => Employees.FirstOrDefault(e => e.Id == id)?.Name ?? "Sin responsable visible";
    public static string Label(Enum value) => value.GetType().GetMember(value.ToString()).FirstOrDefault()
        ?.GetCustomAttribute<DisplayAttribute>()?.GetName() ?? value.ToString();

    public async Task<IActionResult> OnGetAsync(string? tab, Guid? id, bool edit, CancellationToken ct)
    {
        if (!await LoadAccessAsync()) return Forbid();
        await LoadAsync(tab, id, edit && CanEdit, ct);
        return Page();
    }

    public Task<IActionResult> OnPostSaveScopeAsync(SgsiScopeForm scopeForm, CancellationToken ct) =>
        RunAsync(AppActions.SecurityManagementEdit, "alcance", null, true, "Alcance guardado.", async actor =>
        {
            await registry.SaveScopeAsync(scopeForm, actor, ct);
            return null;
        }, () => ScopeForm = scopeForm, ct);

    public Task<IActionResult> OnPostSaveInventoryAsync(SgsiInventoryForm inventoryForm, CancellationToken ct) =>
        RunAsync(AppActions.SecurityManagementEdit, "inventario", inventoryForm.Id, true, "Registro de inventario guardado.",
            async actor => await registry.SaveInventoryAsync(inventoryForm, actor, ct), () => InventoryForm = inventoryForm, ct);

    public Task<IActionResult> OnPostSaveRiskAsync(SgsiRiskForm riskForm, CancellationToken ct) =>
        RunAsync(AppActions.SecurityManagementEdit, "riesgos", riskForm.Id, true, "Evaluación de riesgo guardada.",
            async actor => await registry.SaveRiskAsync(riskForm, actor, ct), () => RiskForm = riskForm, ct);

    public Task<IActionResult> OnPostSaveControlAsync(SgsiControlForm controlForm, CancellationToken ct) =>
        RunAsync(AppActions.SecurityManagementEdit, "soa", controlForm.Id, true, "Control guardado.",
            async actor => await registry.SaveControlAsync(controlForm, actor, ct), () => ControlForm = controlForm, ct);

    public Task<IActionResult> OnPostAcceptRiskAsync(Guid id, int revision, string? justification, bool confirm, CancellationToken ct) =>
        RunAsync(AppActions.SecurityManagementAcceptRisk, "riesgos", id, false, "Aceptación registrada.", async actor =>
        {
            await registry.AcceptRiskAsync(id, revision, justification, confirm, actor, ct);
            return id;
        }, null, ct);

    public Task<IActionResult> OnPostVerifyControlAsync(Guid id, int revision, SgsiVerification outcome, string? notes, CancellationToken ct) =>
        RunAsync(AppActions.SecurityManagementEdit, "soa", id, false, "Verificación registrada.", async actor =>
        {
            await registry.VerifyControlAsync(id, revision, outcome, notes, actor, ct);
            return id;
        }, null, ct);

    public Task<IActionResult> OnPostLinkControlAsync(Guid id, int revision, Guid controlId, bool remove, CancellationToken ct) =>
        RunAsync(AppActions.SecurityManagementEdit, "riesgos", id, false, remove ? "Vínculo retirado." : "Control vinculado.", async actor =>
        {
            await registry.ChangeRiskControlAsync(id, revision, controlId, remove, actor, ct);
            return id;
        }, null, ct);

    public Task<IActionResult> OnPostLinkEvidenceAsync(Guid id, int revision, Guid revisionId, string? purpose, bool remove, CancellationToken ct) =>
        RunAsync(AppActions.SecurityManagementEdit, "soa", id, false, remove ? "Vínculo de evidencia retirado." : "Evidencia vinculada.", async actor =>
        {
            var access = await documents.ForAsync(User, ct);
            await registry.ChangeEvidenceAsync(id, revision, revisionId, purpose, remove, access.CanView, actor, ct);
            return id;
        }, null, ct);

    private async Task<IActionResult> RunAsync(string permission, string tab, Guid? id, bool edit, string notice,
        Func<SgsiRegistryService.Actor, Task<Guid?>> action, Action? restore, CancellationToken ct)
    {
        if (!await LoadAccessAsync() || !(permission == AppActions.SecurityManagementEdit ? CanEdit : CanAcceptRisk)) return Forbid();
        var actorId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(actorId) || actorId.Length > 64) return Forbid();
        if (ModelState.IsValid)
        {
            try
            {
                var employeeName = await db.EmployeeProfiles.Where(e => e.UserId == actorId).Select(e => e.FullName).SingleOrDefaultAsync(ct);
                var actorName = employeeName ?? User.Identity?.Name ?? actorId;
                var target = await action(new(actorId, actorName[..Math.Min(256, actorName.Length)]));
                Notice = notice;
                return RedirectToPage(new { tab, id = target });
            }
            catch (InvalidOperationException ex) { Error = ex.Message; }
            catch (DbUpdateException) { Error = "El registro cambió o la referencia ya está vinculada. Revisa la versión vigente y vuelve a intentarlo."; }
        }
        else Error = "Revisa los campos y los límites indicados.";
        db.ChangeTracker.Clear();
        await LoadAsync(tab, id, edit, ct);
        restore?.Invoke();
        return Page();
    }

    private async Task<bool> LoadAccessAsync()
    {
        if (AppRoles.IsGlobalAdmin(User))
        {
            CanEdit = CanAcceptRisk = true;
            return true;
        }
        var permissions = await actions.GetAllowedActionsAsync(User);
        CanEdit = permissions.Contains(AppActions.SecurityManagementEdit);
        CanAcceptRisk = permissions.Contains(AppActions.SecurityManagementAcceptRisk);
        return permissions.Contains(AppActions.SecurityManagementView);
    }

    private async Task LoadAsync(string? tab, Guid? id, bool edit, CancellationToken ct)
    {
        Tab = tab is "inventario" or "riesgos" or "soa" ? tab : "alcance";
        SelectedId = id;
        Editing = edit;
        if (Tab != "alcance")
            Employees = await db.EmployeeProfiles.AsNoTracking().OrderBy(x => x.FullName)
                .Select(x => new EmployeeOption(x.UserId, x.FullName ?? x.UserId, x.IsActive)).ToListAsync(ct);
        switch (Tab)
        {
            case "inventario":
                await LoadInventoryAsync(ct);
                if (SelectedInventory is { } asset) InventoryForm = SgsiInventoryForm.From(asset);
                if (id is Guid inventoryId) await LoadEventsAsync("inventory", inventoryId, ct);
                break;
            case "riesgos":
                await LoadRisksAsync(id, ct);
                break;
            case "soa":
                await LoadControlsAsync(id, ct);
                break;
            default:
                var scope = await db.Set<SgsiScope>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == SgsiScope.RegistryId, ct);
                if (scope != null) ScopeForm = SgsiScopeForm.From(scope);
                await LoadEventsAsync("scope", SgsiScope.RegistryId, ct);
                break;
        }
        if (id.HasValue && Tab != "alcance" && SelectedInventory == null && SelectedRisk == null && SelectedControl == null)
        {
            SelectedId = null;
            Editing = false;
            Error ??= "El registro seleccionado ya no está disponible.";
        }
    }

    private async Task LoadInventoryAsync(CancellationToken ct) => Inventory = await db.Set<SgsiInventoryEntry>().AsNoTracking()
        .OrderByDescending(x => x.Active).ThenBy(x => x.Kind).ThenBy(x => x.Name).ToListAsync(ct);

    private async Task LoadRisksAsync(Guid? id, CancellationToken ct)
    {
        Risks = await db.Set<SgsiRisk>().AsNoTracking().OrderByDescending(x => x.Impact * x.Likelihood).ThenBy(x => x.Title).ToListAsync(ct);
        AcceptedRevisions = await db.Set<SgsiRiskAcceptance>().AsNoTracking().GroupBy(x => x.RiskId)
            .Select(x => new { RiskId = x.Key, Revision = x.Max(y => y.RiskRevision) })
            .ToDictionaryAsync(x => x.RiskId, x => x.Revision, ct);
        if (SelectedRisk is not { } risk)
        {
            if (Editing) await LoadInventoryAsync(ct);
            return;
        }
        RiskForm = SgsiRiskForm.From(risk);
        await LoadInventoryAsync(ct);
        Controls = await db.Set<SgsiControl>().AsNoTracking().OrderBy(x => x.Code).ToListAsync(ct);
        var linked = await db.Set<SgsiRiskControl>().Where(x => x.RiskId == id).Select(x => x.ControlId).ToListAsync(ct);
        LinkedControls = Controls.Where(c => linked.Contains(c.Id)).ToList();
        Acceptances = await db.Set<SgsiRiskAcceptance>().AsNoTracking().Where(x => x.RiskId == id)
            .OrderByDescending(x => x.RiskRevision).ToListAsync(ct);
        await LoadEventsAsync("risk", risk.Id, ct);
    }

    private async Task LoadControlsAsync(Guid? id, CancellationToken ct)
    {
        Controls = await db.Set<SgsiControl>().AsNoTracking().OrderBy(x => x.Code).ToListAsync(ct);
        if (SelectedControl is not { } control) return;
        ControlForm = SgsiControlForm.From(control);
        LinkedRisks = await db.Set<SgsiRisk>().AsNoTracking().Where(r => db.Set<SgsiRiskControl>()
            .Any(l => l.ControlId == control.Id && l.RiskId == r.Id)).OrderBy(x => x.Title).ToListAsync(ct);
        var access = await documents.ForAsync(User, ct);
        var libraries = access.Libraries;
        if (libraries.Length != 0)
        {
            var published = registry.PublishedEvidence().Where(x => libraries.Contains(x.Document.Library));
            var links = db.Set<SgsiControlEvidence>().AsNoTracking().Where(x => x.ControlId == id);
            Evidence = await (from item in published
                join link in links on item.Id equals link.RevisionId
                orderby item.Title, item.Number descending
                select new EvidenceLink(item.Id, item.DocumentId, item.Number, item.Title, link.Purpose)).ToListAsync(ct);
            if (CanEdit)
                EvidenceOptions = await published.Where(x => !links.Any(l => l.RevisionId == x.Id))
                    .OrderBy(x => x.Title).ThenByDescending(x => x.Number)
                    .Select(x => new SgsiRegistryService.EvidenceRevision(x.Id, x.DocumentId, x.Number, x.Title, x.Document.Library)).ToListAsync(ct);
        }
        await LoadEventsAsync("control", control.Id, ct);
    }

    private async Task LoadEventsAsync(string entity, Guid id, CancellationToken ct) => Events = await db.Set<SgsiRegistryEvent>().AsNoTracking()
        .Where(x => x.EntityType == entity && x.EntityId == id).OrderByDescending(x => x.CreatedAt).Take(16).ToListAsync(ct);
}
