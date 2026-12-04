using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json;
using System.Xml;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace HNControl.Web.Pages.Projects;

[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class WorkspaceModel(
    ApplicationDbContext db,
    IActionAccessService actions,
    ProjectWorkspaceConnections connections,
    NextcloudProjectDocuments documents) : PageModel
{
    private const int MaxListSize = 50;
    public Project Project { get; private set; } = default!;
    public ProjectWorkspace Workspace { get; private set; } = default!;
    public List<ProjectStakeholder> Stakeholders { get; private set; } = [];
    public List<ProjectMilestone> Milestones { get; private set; } = [];
    public List<ProjectWorkspaceEvent> Events { get; private set; } = [];
    public List<OrderRow> Orders { get; private set; } = [];
    public List<ContractRow> Contracts { get; private set; } = [];
    public ProposalSource? Origin { get; private set; }
    public ProjectGoLive GoLive { get; private set; } = new();
    public bool IsAdmin => AppRoles.IsGlobalAdmin(User);
    public bool CanEdit { get; private set; }
    public bool CanCreateOrder => User.IsInRole(AppRoles.Admin) && Project.Status == ProjectStatus.Open
        && Project.Client is { IsActive: true, IsTemporaryLead: false };
    public bool HasWorkspace { get; private set; }
    public bool PlanningConfigured => connections.CanReadSchedule;
    public bool DocumentsConfigured => documents.IsConfigured;
    public ProjectWorkspaceConnections.ExternalSchedule? PlanPreview { get; private set; }
    public NextcloudProjectDocuments.Listing? DocumentPreview { get; private set; }
    public bool PlanUnavailable { get; private set; }
    public bool DocumentsUnavailable { get; private set; }
    public bool PrintCharter { get; private set; }
    [TempData] public string? Notice { get; set; }
    [TempData] public string? Error { get; set; }
    public record OrderRow(Guid Id, string Title, ServiceOrderStatus Status, bool Signed);
    public record ContractRow(Guid Id, string Label, string Number);
    public record ProposalSource(Guid Id, string EstimateNumber);

    public class CharterInput
    {
        [StringLength(400)] public string? Objective { get; set; }
        [StringLength(800)] public string? Scope { get; set; }
        [StringLength(6400)] public string? Charter { get; set; }
        [StringLength(2000)] public string? SuccessCriteria { get; set; }
    }

    public class StakeholderInput
    {
        [Required, StringLength(160)] public string Name { get; set; } = "";
        [Required, StringLength(120)] public string Role { get; set; } = "";
        [EmailAddress, StringLength(256)] public string? Email { get; set; }
    }

    public class MilestoneInput
    {
        [Required, StringLength(160)] public string Title { get; set; } = "";
        [StringLength(160)] public string? Owner { get; set; }
        [Required] public DateOnly? Start { get; set; }
        [Required] public DateOnly? End { get; set; }
    }

    public async Task<IActionResult> OnGetAsync(Guid id, CancellationToken ct)
    {
        var blocked = await LoadAsync(id, ct);
        if (blocked != null) return blocked;
        if (HasWorkspace)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            await Task.WhenAll(ReadPlanPreviewAsync(timeout.Token), ReadDocumentPreviewAsync(timeout.Token));
            ct.ThrowIfCancellationRequested();
        }
        return Page();
    }

    private async Task ReadPlanPreviewAsync(CancellationToken ct)
    {
        if (!PlanningConfigured || Workspace.OpenProjectId is not long planId) return;
        try { PlanPreview = await connections.GetScheduleAsync(planId, ct); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or
            JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            PlanUnavailable = true;
        }
    }

    private async Task ReadDocumentPreviewAsync(CancellationToken ct)
    {
        if (!DocumentsConfigured) return;
        try { DocumentPreview = await documents.ListAsync(Project.Id, null, ct); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or
            XmlException or InvalidOperationException or IOException)
        {
            DocumentsUnavailable = true;
        }
    }

    public async Task<IActionResult> OnGetCharterAsync(Guid id, CancellationToken ct)
    {
        var loaded = await LoadAsync(id, ct);
        if (loaded is not null) return loaded;

        PrintCharter = true;
        return Page();
    }

    public Task<IActionResult> OnPostCharterAsync(Guid id, int revision, CharterInput input, CancellationToken ct) =>
        ChangeAsync(id, revision, "Acta y definición actualizadas", "acta", (project, workspace) =>
        {
            project.Objective = input.Objective?.Trim() ?? "";
            project.Scope = input.Scope?.Trim() ?? "";
            workspace.Charter = input.Charter?.Trim() ?? "";
            workspace.SuccessCriteria = input.SuccessCriteria?.Trim() ?? "";
            return Task.FromResult<string?>(null);
        }, ct);

    public Task<IActionResult> OnPostStakeholderAsync(Guid id, int revision, StakeholderInput input, CancellationToken ct) =>
        ChangeAsync(id, revision, "Interesado registrado", "interesados", (_, workspace) =>
        {
            var list = workspace.GetStakeholders();
            if (list.Count >= MaxListSize) return Task.FromResult<string?>("Se permiten hasta 50 interesados.");
            var name = input.Name.Trim();
            var role = input.Role.Trim();
            if (name.Length == 0 || role.Length == 0)
                return Task.FromResult<string?>("Indica el nombre y la participación del interesado.");
            list.Add(new ProjectStakeholder(Guid.NewGuid(), name, role, input.Email?.Trim() ?? ""));
            workspace.StakeholdersJson = JsonSerializer.Serialize(list);
            return Task.FromResult<string?>(null);
        }, ct);

    public Task<IActionResult> OnPostRemoveStakeholderAsync(Guid id, int revision, Guid stakeholderId, CancellationToken ct) =>
        ChangeAsync(id, revision, "Interesado retirado", "interesados", (_, workspace) =>
        {
            var list = workspace.GetStakeholders();
            if (list.RemoveAll(x => x.Id == stakeholderId) == 0)
                return Task.FromResult<string?>("El interesado ya no está en el expediente.");
            workspace.StakeholdersJson = JsonSerializer.Serialize(list);
            return Task.FromResult<string?>(null);
        }, ct);

    public Task<IActionResult> OnPostMilestoneAsync(Guid id, int revision, MilestoneInput input, CancellationToken ct) =>
        ChangeAsync(id, revision, "Hito registrado", "cronograma", (_, workspace) =>
        {
            var list = workspace.GetMilestones();
            if (list.Count >= MaxListSize) return Task.FromResult<string?>("Se permiten hasta 50 hitos.");
            if (!input.Start.HasValue || !input.End.HasValue || input.End < input.Start)
                return Task.FromResult<string?>("Indica fechas válidas de inicio y fin.");
            if (string.IsNullOrWhiteSpace(input.Title))
                return Task.FromResult<string?>("Indica el nombre del hito.");
            list.Add(new ProjectMilestone(Guid.NewGuid(), input.Title.Trim(), input.Owner?.Trim() ?? "",
                input.Start.Value, input.End.Value, false));
            workspace.MilestonesJson = JsonSerializer.Serialize(list);
            return Task.FromResult<string?>(null);
        }, ct);

    public Task<IActionResult> OnPostChangeMilestoneAsync(Guid id, int revision, Guid milestoneId, bool remove, CancellationToken ct) =>
        ChangeAsync(id, revision, remove ? "Hito retirado" : "Estado de hito actualizado", "cronograma", (_, workspace) =>
        {
            var list = workspace.GetMilestones();
            var index = list.FindIndex(x => x.Id == milestoneId);
            if (index < 0) return Task.FromResult<string?>("El hito ya no está en el expediente.");
            if (remove) list.RemoveAt(index);
            else list[index] = list[index] with { Done = !list[index].Done };
            workspace.MilestonesJson = JsonSerializer.Serialize(list);
            return Task.FromResult<string?>(null);
        }, ct);

    public Task<IActionResult> OnPostGoLiveAsync(Guid id, int revision, ProjectGoLive input, bool complete, CancellationToken ct) =>
        ChangeAsync(id, revision, complete ? "Go Live confirmado y proyecto cerrado" : "Evidencia de Go Live actualizada",
            "go-live", async (project, workspace) =>
            {
                var orders = db.ServiceOrders.AsNoTracking().Where(x =>
                    x.ProjectId == project.Id && x.ClientId == project.ClientId);
                var linkedOrder = input.OrderId.HasValue
                    ? await orders.Where(x => x.Id == input.OrderId.Value).Select(x => new
                    {
                        x.Status,
                        ClientSigned = x.Signatures.Any(s => s.Role == SignatureRole.Client && s.StoragePath != ""),
                        TechnicianSigned = x.Signatures.Any(s => s.Role == SignatureRole.Technician && s.StoragePath != "")
                    }).FirstOrDefaultAsync(ct)
                    : null;
                if (input.OrderId.HasValue && linkedOrder is null)
                    return "La orden seleccionada no pertenece a este proyecto.";

                input.ExternalOrderEvidence = input.ExternalOrderEvidence?.Trim();
                input.Evidence = input.Evidence?.Trim();
                var verifiedOrder = linkedOrder is { Status: ServiceOrderStatus.Finalized, ClientSigned: true, TechnicianSigned: true };
                if (complete && !input.CanComplete(verifiedOrder))
                    return "Para cerrar, comprueba la orden firmada y finalizada, marca todas las verificaciones y registra sus referencias.";

                workspace.GoLiveJson = JsonSerializer.Serialize(input);
                if (complete)
                {
                    workspace.GoLiveAt = DateTime.UtcNow;
                    workspace.GoLiveBy = Actor();
                    project.Status = ProjectStatus.Closed;
                    project.ClosedAt = workspace.GoLiveAt;
                    project.ClosedByUserId = User.FindFirstValue(ClaimTypes.NameIdentifier);
                }
                return null;
            }, ct, adminOnly: complete);

    private async Task<IActionResult?> LoadAsync(Guid id, CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking().Include(x => x.Client).Include(x => x.AssignedEmployee)
            .FirstOrDefaultAsync(x => x.Id == id, ct);
        if (project is null) return NotFound();
        var canManage = await CanManageAsync();
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!canManage && (string.IsNullOrEmpty(userId) || project.AssignedUserId != userId))
            return Forbid();

        Project = project;
        CanEdit = canManage && project.Status == ProjectStatus.Open;
        var workspace = await db.Set<ProjectWorkspace>().AsNoTracking().FirstOrDefaultAsync(x => x.ProjectId == id, ct);
        HasWorkspace = workspace is not null;
        Workspace = workspace ?? new() { ProjectId = id };
        Stakeholders = Workspace.GetStakeholders().OrderBy(x => x.Name).ToList();
        Milestones = Workspace.GetMilestones().OrderBy(x => x.Start).ThenBy(x => x.End).ToList();
        GoLive = Workspace.GetGoLive();
        Events = await db.Set<ProjectWorkspaceEvent>().AsNoTracking().Where(x => x.ProjectId == id)
            .OrderByDescending(x => x.CreatedAt).Take(30).ToListAsync(ct);
        Orders = await db.ServiceOrders.AsNoTracking().Where(x => x.ProjectId == id && x.ClientId == project.ClientId)
            .OrderByDescending(x => x.CreatedAt).Select(x => new OrderRow(x.Id, x.Title, x.Status,
                x.Status == ServiceOrderStatus.Finalized
                && x.Signatures.Any(s => s.Role == SignatureRole.Client && s.StoragePath != "")
                && x.Signatures.Any(s => s.Role == SignatureRole.Technician && s.StoragePath != ""))).ToListAsync(ct);
        Contracts = await db.ClientServiceContracts.AsNoTracking().Where(x => x.ProjectId == id && x.ClientId == project.ClientId)
            .OrderBy(x => x.Label).Select(x => new ContractRow(x.Id, x.Label, x.ContractNumber)).ToListAsync(ct);
        Origin = await db.SolutionProposals.AsNoTracking().Where(x => x.ProjectId == id && x.ClientId == project.ClientId)
            .Select(x => new ProposalSource(x.Id, x.EstimateNumber)).FirstOrDefaultAsync(ct);
        return null;
    }

    private async Task<IActionResult> ChangeAsync(Guid id, int revision, string action, string anchor,
        Func<Project, ProjectWorkspace, Task<string?>> change, CancellationToken ct, bool adminOnly = false)
    {
        if (adminOnly ? !IsAdmin : !await CanManageAsync())
            return Forbid();
        var project = await db.Projects.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (project is null) return NotFound();
        if (project.Status == ProjectStatus.Closed)
            return ShowError(id, "El proyecto ya está cerrado.", anchor);
        if (!ModelState.IsValid)
        {
            var message = ModelState.Values.SelectMany(x => x.Errors).Select(x => x.ErrorMessage)
                .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
            return ShowError(id, message ?? "Verifica los datos capturados.", anchor);
        }

        var workspace = await db.Set<ProjectWorkspace>().FirstOrDefaultAsync(x => x.ProjectId == id, ct);
        if ((workspace?.Revision ?? 0) != revision)
            return ShowError(id, "El expediente cambió. Revisa la última versión y vuelve a intentar.", anchor);

        var isNew = workspace is null;
        workspace ??= new() { ProjectId = id };
        var error = await change(project, workspace);
        if (error is not null) return ShowError(id, error, anchor);

        var now = DateTime.UtcNow;
        workspace.UpdatedAt = project.UpdatedAt = now;
        workspace.Revision++;
        if (isNew) db.Set<ProjectWorkspace>().Add(workspace);
        db.Set<ProjectWorkspaceEvent>().Add(new() { Id = Guid.NewGuid(), ProjectId = id, Actor = Actor(), Action = action, CreatedAt = now });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException
            || isNew && ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return ShowError(id, "Otro usuario guardó cambios antes. Revisa la última versión del expediente.", anchor);
        }

        Notice = action;
        return RedirectToPage(null, null, new { id }, anchor);
    }

    private Task<bool> CanManageAsync() => IsAdmin
        ? Task.FromResult(true)
        : actions.HasActionAsync(User, AppActions.ProjectsEdit);

    private string Actor()
    {
        var actor = User.Identity?.Name ?? User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "Usuario interno";
        return actor.Length > 256 ? actor[..256] : actor;
    }

    private IActionResult ShowError(Guid id, string message, string anchor)
    {
        Error = message;
        return RedirectToPage(null, null, new { id }, anchor);
    }
}

public sealed record ProjectHeading(Project Project, string Tab, bool CanEdit, bool WentLive = false);
