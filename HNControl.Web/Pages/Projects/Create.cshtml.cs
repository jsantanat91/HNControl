using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Security.Cryptography;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace HNControl.Web.Pages.Projects;

[Authorize(Roles = AppRoles.Admin + "," + AppRoles.SuperAdmin)]
public class CreateModel(ApplicationDbContext db, ProjectWorkspaceProvisioner provisioner,
    IDataProtectionProvider protection, ILogger<CreateModel> logger) : PageModel
{
    private readonly IDataProtector _draftProtector = protection.CreateProtector("HNControl.Projects.Create.v1");

    public SelectList ClientItems { get; private set; } = default!;
    public SelectList EmployeeItems { get; private set; } = default!;
    public MultiSelectList ContractItems { get; private set; } = default!;

    [BindProperty] public InputModel Input { get; set; } = new();
    [BindProperty] public string? DraftToken { get; set; }
    [BindProperty(SupportsGet = true)] public Guid? ProposalId { get; set; }
    public string? ProposalNumber { get; private set; }
    public string? Error { get; private set; }

    public class InputModel
    {
        [Required(ErrorMessage = "Cliente es requerido.")] public Guid ClientId { get; set; }
        [Required(ErrorMessage = "Responsable es requerido.")] public string ResponsibleUserId { get; set; } = "";
        [Required(ErrorMessage = "El nombre del proyecto es requerido.")]
        [MaxLength(200)] public string Title { get; set; } = "";

        [DataType(DataType.DateTime)] public DateTime StartDate { get; set; } = DateTime.UtcNow;
        [DataType(DataType.DateTime)] public DateTime? EstimatedEndDate { get; set; } = DateTime.UtcNow.AddDays(7);
        [MaxLength(400)] public string Objective { get; set; } = "";
        [MaxLength(1200)] public string Scope { get; set; } = "";
        [MaxLength(4000)] public string Description { get; set; } = "";
        [MaxLength(8000)] public string AccessNotes { get; set; } = "";
        [MaxLength(2000)] public string Comments { get; set; } = "";
        public List<Guid> ContractIds { get; set; } = new();
    }

    public async Task<IActionResult> OnGetAsync(Guid? clientId = null, CancellationToken ct = default)
    {
        if (clientId.HasValue) Input.ClientId = clientId.Value;
        if (ProposalId.HasValue)
        {
            var (proposal, response) = await ResolveProposalAsync(ct);
            if (response != null) return response;
            ApplyProposal(proposal!);
            Input.Title = proposal!.ClientServiceContract!.Label;
        }

        DraftToken = _draftProtector.Protect(Guid.NewGuid().ToString("N"));
        await LoadListsAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        var projectId = ReadDraftId();
        SolutionProposal? sourceProposal = null;
        if (ProposalId.HasValue)
        {
            var (proposal, response) = await ResolveProposalAsync(ct);
            if (response != null) return response;
            sourceProposal = proposal!;
            ApplyProposal(sourceProposal);
        }

        if (await db.Projects.AnyAsync(p => p.Id == projectId, ct))
            return await OpenPreparedWorkspaceAsync(projectId, ct);

        await LoadListsAsync(ct);
        if (!await db.Clients.AnyAsync(c => c.Id == Input.ClientId && c.IsActive && !c.IsTemporaryLead, ct))
            ModelState.AddModelError("Input.ClientId", "Selecciona un cliente activo.");
        if (!await db.EmployeeProfiles.AnyAsync(e => e.UserId == Input.ResponsibleUserId, ct))
            ModelState.AddModelError("Input.ResponsibleUserId", "Selecciona el responsable del proyecto.");

        var selected = Input.ContractIds.Distinct().ToList();
        var available = db.ClientServiceContracts.Where(c => c.ClientId == Input.ClientId
            && c.ProjectId == null && selected.Contains(c.Id));
        if (selected.Count > 0 && await available.CountAsync(ct) != selected.Count)
            ModelState.AddModelError("Input.ContractIds", "Selecciona contratos disponibles del cliente.");
        if (sourceProposal == null && selected.Count > 0 && await db.SolutionProposals.AnyAsync(x =>
            x.ClientServiceContractId != null && selected.Contains(x.ClientServiceContractId.Value), ct))
            ModelState.AddModelError("Input.ContractIds", "Los contratos que vienen de una propuesta deben iniciar su proyecto desde la propuesta.");

        if (string.IsNullOrWhiteSpace(Input.Title))
            ModelState.AddModelError("Input.Title", "El nombre del proyecto es requerido.");
        if (!ModelState.IsValid)
        {
            Error = "Revisa los campos señalados.";
            return Page();
        }

        var start = TimeUtil.UtcDateTime(Input.StartDate);
        var end = TimeUtil.UtcDateTime(Input.EstimatedEndDate ?? start.AddDays(7));
        if (end < start)
        {
            Error = "La fecha estimada debe ser posterior o igual al inicio.";
            return Page();
        }

        var now = DateTime.UtcNow;
        var project = new Project
        {
            Id = projectId,
            ClientId = Input.ClientId,
            AssignedUserId = Input.ResponsibleUserId,
            Title = Input.Title.Trim(),
            StartDate = start,
            EstimatedEndDate = end,
            Objective = Input.Objective?.Trim() ?? "",
            Scope = Input.Scope?.Trim() ?? "",
            ActivityDescription = Input.Description?.Trim() ?? "",
            AdditionalComments = Input.Comments?.Trim() ?? "",
            AccessNotes = Input.AccessNotes?.Trim() ?? "",
            Status = ProjectStatus.Open,
            CreatedAt = now,
            UpdatedAt = now
        };

        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            db.Projects.Add(project);
            db.Add(new ProjectWorkspace { Project = project, ProjectId = projectId, UpdatedAt = now });
            if (sourceProposal != null)
            {
                sourceProposal.Project = project;
                sourceProposal.UpdatedAt = now;
            }
            await db.SaveChangesAsync(ct);
            if (selected.Count > 0)
            {
                var linked = await available.ExecuteUpdateAsync(update => update
                    .SetProperty(c => c.ProjectId, (Guid?)projectId)
                    .SetProperty(c => c.UpdatedAt, now), ct);
                if (linked != selected.Count)
                {
                    Error = "Un contrato cambió mientras guardabas. Actualiza la selección y vuelve a intentar.";
                    return Page();
                }
            }
            await transaction.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException) when (sourceProposal != null)
        {
            TempData["Error"] = "La propuesta cambió mientras preparabas el proyecto. Consulta su estado.";
            return RedirectToPage("/Sales/ProposalSigning", new { id = sourceProposal.Id });
        }
        catch (DbUpdateException ex)
        {
            db.ChangeTracker.Clear();
            if (await db.Projects.AnyAsync(x => x.Id == projectId, ct))
                return await OpenPreparedWorkspaceAsync(projectId, ct);
            logger.LogWarning("No se pudo guardar el proyecto {ProjectId}: {ErrorType}", projectId, ex.GetType().Name);
            Error = "No se pudo guardar el expediente. Revisa los datos y vuelve a intentar.";
            return Page();
        }
        catch (PostgresException ex)
        {
            logger.LogWarning("No se pudo guardar el proyecto {ProjectId}: {SqlState}", projectId, ex.SqlState);
            Error = "No se pudo guardar el expediente. Intenta de nuevo.";
            return Page();
        }

        return await OpenPreparedWorkspaceAsync(projectId, ct);
    }

    private Guid ReadDraftId()
    {
        if (string.IsNullOrEmpty(DraftToken)) return RenewDraft();

        try
        {
            if (Guid.TryParseExact(_draftProtector.Unprotect(DraftToken), "N", out var id) && id != Guid.Empty)
                return id;
        }
        catch (CryptographicException) { }

        var next = RenewDraft();
        ModelState.Remove(nameof(DraftToken));
        ModelState.AddModelError(string.Empty, "Se renovó el formulario. Confirma los datos y vuelve a guardar.");
        return next;
    }

    private Guid RenewDraft()
    {
        var id = Guid.NewGuid();
        DraftToken = _draftProtector.Protect(id.ToString("N"));
        return id;
    }

    private async Task<IActionResult> OpenPreparedWorkspaceAsync(Guid id, CancellationToken ct)
    {
        if (!await db.Projects.AnyAsync(p => p.Id == id && p.Status == ProjectStatus.Open, ct))
            return RedirectToPage("/Projects/Workspace", new { id });

        var actor = User.Identity?.Name ?? User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "Usuario interno";
        var preparation = await provisioner.PrepareAsync(id, actor, ct);
        var pending = new List<string>();
        if (preparation.Plan != ProjectWorkspaceProvisioner.State.Ready) pending.Add("Plan de trabajo");
        if (preparation.Documents != ProjectWorkspaceProvisioner.State.Ready) pending.Add("Documentos");
        if (pending.Count == 0) TempData["Notice"] = "Expediente, plan y carpeta de documentos preparados.";
        else TempData["ProjectWarning"] = $"El expediente se guardó. Quedó pendiente preparar {string.Join(" y ", pending)}. Puedes reintentarlo en el expediente.";
        return RedirectToPage("/Projects/Workspace", new { id });
    }

    private void ApplyProposal(SolutionProposal source)
    {
        ProposalNumber = source.EstimateNumber;
        Input.ClientId = source.ClientId;
        Input.ContractIds = [source.ClientServiceContractId!.Value];
        ModelState.Remove("Input.ClientId");
        ModelState.Remove("Input.ContractIds");
    }

    private async Task<(SolutionProposal? Proposal, IActionResult? Response)> ResolveProposalAsync(CancellationToken ct)
    {
        if (!AppRoles.IsGlobalAdmin(User)) return (null, Forbid());
        var proposal = await db.SolutionProposals.Include(x => x.ClientServiceContract)
            .SingleOrDefaultAsync(x => x.Id == ProposalId, ct);
        if (proposal == null) return (null, NotFound());
        if (!ProposalSigningService.CanCreateContract(proposal) || !await ProposalSigningService.HasSignedContractAsync(db, proposal)
            || proposal.ClientServiceContract == null || proposal.ClientServiceContract.ClientId != proposal.ClientId)
            return (null, BadRequest("Completa la firma de ambas partes en la propuesta y el contrato antes de preparar el proyecto."));
        if (proposal.ProjectId.HasValue)
            return (null, RedirectToPage("/Projects/Workspace", new { id = proposal.ProjectId }));
        if (proposal.ClientServiceContract.ProjectId.HasValue)
            return (null, BadRequest("El contrato ya está vinculado a un proyecto. Revisa el expediente antes de continuar."));
        return (proposal, null);
    }

    public async Task<IActionResult> OnGetContractsAsync(Guid clientId) =>
        new JsonResult((await ServiceOrderFormData.ContractsAsync(db, clientId, null)).Where(x => x.ProjectId == null));

    private async Task LoadListsAsync(CancellationToken ct)
    {
        var clients = await db.Clients.AsNoTracking().Where(c => c.IsActive && !c.IsTemporaryLead)
            .OrderBy(c => c.Name).ToListAsync(ct);
        ClientItems = new SelectList(clients, "Id", "Name", Input.ClientId);
        var employees = await db.EmployeeProfiles.AsNoTracking().OrderBy(e => e.FullName).ToListAsync(ct);
        EmployeeItems = new SelectList(employees, "UserId", "FullName", Input.ResponsibleUserId);
        var contracts = await ServiceOrderFormData.ContractsAsync(db, Input.ClientId, null);
        ContractItems = new MultiSelectList(contracts.Where(x => x.ProjectId == null), "Id", "Text", Input.ContractIds);
    }
}
