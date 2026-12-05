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
    public List<ClientContact> AvailableContacts { get; private set; } = [];
    public bool CanChooseClientContact { get; private set; }
    public bool CanAddClientContact { get; private set; }
    public List<ProjectMilestone> Milestones { get; private set; } = [];
    public List<ProjectWorkspaceEvent> Events { get; private set; } = [];
    public List<OrderRow> Orders { get; private set; } = [];
    public List<ContractRow> Contracts { get; private set; } = [];
    public ProposalSource? Origin { get; private set; }
    public ProjectGoLive GoLive { get; private set; } = new();
    public bool CanCloseWithHandover { get; private set; }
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
    [TempData] public string? StakeholderNotice { get; set; }
    [TempData] public string? StakeholderError { get; set; }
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
        public Guid? StakeholderId { get; set; }
        public Guid? ClientContactId { get; set; }
        [StringLength(180, ErrorMessage = "El nombre admite hasta 180 caracteres.")] public string? Name { get; set; }
        [Required(ErrorMessage = "Indica la participación en el proyecto.")]
        [StringLength(120, ErrorMessage = "La participación admite hasta 120 caracteres.")]
        public string Role { get; set; } = "";
        [StringLength(256, ErrorMessage = "El correo admite hasta 256 caracteres.")] public string? Email { get; set; }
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
            if (IsAdmin && CanEdit)
                CanCloseWithHandover = await ProjectHandoverService.IsReadyToCloseAsync(db, Project, Workspace, GoLive, ct);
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

    public async Task<IActionResult> OnGetCharterPdfAsync(Guid id, CancellationToken ct)
    {
        var blocked = await LoadAsync(id, ct);
        if (blocked is not null) return blocked;
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(ProjectCharterPdf.Render(Project, Workspace), "application/pdf", $"Acta-inicio-{id:N}-r{Workspace.Revision:00}.pdf");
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

    public Task<IActionResult> OnPostStakeholderAsync(Guid id, int revision, StakeholderInput input, CancellationToken ct)
    {
        var action = input.StakeholderId.HasValue ? "Interesado actualizado" : "Interesado registrado";
        var stakeholderName = "";
        return ChangeAsync(id, revision, action, "interesados", async (project, workspace) =>
        {
            var list = workspace.GetStakeholders();
            var index = list.FindIndex(x => x.Id == input.StakeholderId);
            if (input.StakeholderId.HasValue && index < 0) return "El interesado ya no está en el expediente.";
            if (index < 0 && list.Count >= MaxListSize) return "Se permiten hasta 50 interesados.";

            var role = input.Role?.Trim() ?? "";
            if (role.Length is < 1 or > 120) return "Indica la participación en el proyecto.";

            var name = input.Name?.Trim() ?? "";
            var email = input.Email?.Trim() ?? "";
            if (index >= 0 && !input.ClientContactId.HasValue && name.Length == 0 && email.Length == 0)
            {
                stakeholderName = list[index].Name;
                list[index] = list[index] with { Role = role };
            }
            else
            {
                var (contact, error) = await ResolveStakeholderContactAsync(project.ClientId, input.ClientContactId, name, email, role, ct);
                if (contact is null) return error;

                email = contact.Email.Trim();
                if (list.Any(x => x.Id != input.StakeholderId
                    && (x.ClientContactId == contact.Id || SameEmail(x.Email, email))))
                    return "Ya hay un interesado registrado con ese correo.";

                stakeholderName = contact.Name.Trim();
                var person = new ProjectStakeholder(input.StakeholderId ?? Guid.NewGuid(), stakeholderName, role, email, contact.Id);
                if (index < 0) list.Add(person);
                else list[index] = person;
                if (db.Entry(contact).State == EntityState.Detached)
                    db.ClientContacts.Add(contact);
            }

            workspace.StakeholdersJson = JsonSerializer.Serialize(list);
            return null;
        }, ct, lockContactBook: true, historyDescription: () => $"{action} · {stakeholderName}");
    }

    public Task<IActionResult> OnPostRemoveStakeholderAsync(Guid id, int revision, Guid stakeholderId, CancellationToken ct)
    {
        var stakeholderName = "";
        return ChangeAsync(id, revision, "Interesado retirado", "interesados", (_, workspace) =>
        {
            var list = workspace.GetStakeholders();
            var person = list.Find(x => x.Id == stakeholderId);
            if (person is null)
                return Task.FromResult<string?>("El interesado ya no está en el expediente.");
            stakeholderName = person.Name;
            list.Remove(person);
            workspace.StakeholdersJson = JsonSerializer.Serialize(list);
            return Task.FromResult<string?>(null);
        }, ct, historyDescription: () => $"Interesado retirado · {stakeholderName}");
    }

    private async Task<(ClientContact? Contact, string Error)> ResolveStakeholderContactAsync(
        Guid clientId, Guid? contactId, string name, string email, string role, CancellationToken ct)
    {
        if (!await CanReadClientContactsAsync(clientId, ct))
            return (null, "Necesitas acceso a los contactos del cliente.");

        if (contactId.HasValue)
        {
            var selected = await db.ClientContacts.FirstOrDefaultAsync(
                x => x.ClientId == clientId && x.Id == contactId.Value, ct);
            return selected is not null && IsEligibleContact(selected)
                ? (selected, "")
                : (null, "Selecciona un contacto de este cliente que tenga nombre y correo válido.");
        }

        if (!await CanWriteClientContactsAsync())
            return (null, "Necesitas permiso para editar los contactos del cliente.");
        if (name.Length is < 2 or > 180 || !ProjectStakeholder.IsValidEmail(email))
            return (null, "Indica el nombre completo y un correo electrónico válido.");

        var normalizedEmail = email.ToLowerInvariant();
        var matches = await db.ClientContacts.Where(x => x.ClientId == clientId && x.Email.Trim().ToLower() == normalizedEmail)
            .OrderByDescending(x => x.IsPrimary).ThenBy(x => x.Id).ToListAsync(ct);
        var existing = matches.FirstOrDefault(x => string.Equals(x.Name.Trim(), name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) return (existing, "");
        if (matches.Count > 0) return (null, "Ese correo pertenece a un contacto del cliente con otro nombre. Selecciónalo en «Vincular contacto».");

        return (new ClientContact { ClientId = clientId, Name = name, Email = email, Role = role }, "");
    }

    private static bool IsEligibleContact(ClientContact contact) =>
        contact.Name.Trim().Length is >= 2 and <= 180 && ProjectStakeholder.IsValidEmail(contact.Email);

    private static bool SameEmail(string? left, string right) =>
        string.Equals(left?.Trim(), right, StringComparison.OrdinalIgnoreCase);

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
                if (complete && !await ProjectHandoverService.IsReadyToCloseAsync(db, project, workspace, input, ct))
                    return "Para cerrar Go Live, guarda las verificaciones y reúne todas las firmas en el acta de entrega vigente.";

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
            }, ct, adminOnly: complete, lockProject: complete);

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
        if (CanEdit && await CanReadClientContactsAsync(project.ClientId, ct))
        {
            CanChooseClientContact = true;
            CanAddClientContact = await CanWriteClientContactsAsync();
            var contacts = await db.ClientContacts.AsNoTracking().Where(x => x.ClientId == project.ClientId)
                .OrderByDescending(x => x.IsPrimary).ThenBy(x => x.Name).ToListAsync(ct);
            AvailableContacts = contacts.Where(IsEligibleContact)
                .Where(c => !Stakeholders.Any(s => s.ClientContactId == c.Id || SameEmail(s.Email, c.Email.Trim()))).ToList();
        }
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
        Func<Project, ProjectWorkspace, Task<string?>> change, CancellationToken ct, bool adminOnly = false,
        bool lockContactBook = false, Func<string>? historyDescription = null, bool lockProject = false)
    {
        if (adminOnly ? !IsAdmin : !await CanManageAsync())
            return Forbid();
        var lockProjectRow = lockContactBook || lockProject;
        await using var transaction = lockProjectRow ? await db.Database.BeginTransactionAsync(ct) : null;
        if (lockProjectRow && db.Database.IsNpgsql())
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM \"Projects\" WHERE \"Id\" = {id} FOR UPDATE", ct);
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
        if (lockContactBook) await ClientContactDirectory.LockAsync(db, project.ClientId, ct);
        var error = await change(project, workspace);
        if (error is not null) return ShowError(id, error, anchor);

        var now = DateTime.UtcNow;
        workspace.UpdatedAt = project.UpdatedAt = now;
        workspace.Revision++;
        if (isNew) db.Set<ProjectWorkspace>().Add(workspace);
        db.Set<ProjectWorkspaceEvent>().Add(new()
        {
            Id = Guid.NewGuid(), ProjectId = id, Actor = Actor(), Action = historyDescription?.Invoke() ?? action, CreatedAt = now
        });
        try
        {
            await db.SaveChangesAsync(ct);
            if (transaction is not null) await transaction.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException
            || isNew && ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return ShowError(id, "Otro usuario guardó cambios antes. Revisa la última versión del expediente.", anchor);
        }

        if (anchor == "interesados") StakeholderNotice = action;
        else Notice = action;
        return RedirectToPage(null, null, new { id }, anchor);
    }

    private Task<bool> CanManageAsync() => IsAdmin
        ? Task.FromResult(true)
        : actions.HasActionAsync(User, AppActions.ProjectsEdit);

    private async Task<bool> CanReadClientContactsAsync(Guid clientId, CancellationToken ct)
    {
        if (IsAdmin || await actions.HasActionAsync(User, AppActions.ClientsView)) return true;
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        return !string.IsNullOrWhiteSpace(userId) && await actions.HasActionAsync(User, AppActions.ClientsViewOwn)
            && await db.Clients.AnyAsync(x => x.Id == clientId && x.OwnerUserId == userId, ct);
    }

    private Task<bool> CanWriteClientContactsAsync() =>
        IsAdmin ? Task.FromResult(true) : actions.HasActionAsync(User, AppActions.ClientsEdit);

    private string Actor()
    {
        var actor = User.Identity?.Name ?? User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "Usuario interno";
        return actor.Length > 256 ? actor[..256] : actor;
    }

    private IActionResult ShowError(Guid id, string message, string anchor)
    {
        if (anchor == "interesados") StakeholderError = message;
        else Error = message;
        return RedirectToPage(null, null, new { id }, anchor);
    }
}

public sealed record ProjectHeading(Project Project, string Tab, bool CanEdit, bool WentLive = false);
