using System.ComponentModel.DataAnnotations;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Pages.Projects;

[Authorize(Roles = AppRoles.Admin + "," + AppRoles.SuperAdmin)]
public class EditModel : PageModel
{
    private readonly ApplicationDbContext _db;

    public EditModel(ApplicationDbContext db) => _db = db;

    public SelectList ClientItems { get; set; } = default!;
    public SelectList EmployeeItems { get; set; } = default!;
    public MultiSelectList ContractItems { get; set; } = default!;

    [BindProperty] public InputModel Input { get; set; } = new();

    public string? Error { get; set; }
    public bool ClientLocked { get; private set; }

    public class InputModel
    {
        [Required] public Guid Id { get; set; }

        [Required(ErrorMessage = "Cliente es requerido.")]
        public Guid ClientId { get; set; }

        [Required(ErrorMessage = "Responsable es requerido.")]
        public string ResponsibleUserId { get; set; } = "";

        [Required(ErrorMessage = "El nombre del proyecto es requerido.")]
        [MaxLength(200)]
        public string Title { get; set; } = "";

        [DataType(DataType.DateTime)]
        public DateTime StartDate { get; set; } = DateTime.UtcNow;

        [DataType(DataType.DateTime)]
        public DateTime? EstimatedEndDate { get; set; } = DateTime.UtcNow.AddDays(7);

        [MaxLength(400)]
        public string Objective { get; set; } = "";

        [MaxLength(1200)]
        public string Scope { get; set; } = "";

        [MaxLength(4000)] public string Description { get; set; } = "";
        [MaxLength(8000)] public string AccessNotes { get; set; } = "";
        [MaxLength(2000)] public string Comments { get; set; } = "";
        public List<Guid> ContractIds { get; set; } = new();
    }

    public async Task<IActionResult> OnGetAsync(Guid id)
    {
        var p = await _db.Projects.FirstOrDefaultAsync(x => x.Id == id);
        if (p == null) return NotFound();
        if (p.Status == ProjectStatus.Closed) return RedirectToPage("/Projects/Workspace", new { id });
        ClientLocked = await IsClientLockedAsync(id);

        var linkedContractIds = await _db.ClientServiceContracts
            .Where(c => c.ProjectId == p.Id)
            .Select(c => c.Id)
            .ToListAsync();

        Input = new InputModel
        {
            Id = p.Id,
            ClientId = p.ClientId,
            ResponsibleUserId = p.AssignedUserId,
            Title = p.Title,
            StartDate = p.StartDate,
            EstimatedEndDate = p.EstimatedEndDate,
            Objective = p.Objective,
            Scope = p.Scope,
            Description = p.ActivityDescription,
            AccessNotes = p.AccessNotes,
            Comments = p.AdditionalComments,
            ContractIds = linkedContractIds
        };

        await LoadListsAsync();
        await LoadContractItemsAsync(Input.ClientId, p.Id, Input.ContractIds);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(HttpContext.RequestAborted);
        if (_db.Database.IsNpgsql())
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM \"Projects\" WHERE \"Id\" = {Input.Id} FOR UPDATE", HttpContext.RequestAborted);
        var p = await _db.Projects.FirstOrDefaultAsync(x => x.Id == Input.Id);
        if (p == null) return NotFound();
        if (p.Status == ProjectStatus.Closed) return RedirectToPage("/Projects/Workspace", new { id = p.Id });

        ClientLocked = await IsClientLockedAsync(p.Id);
        if (ClientLocked && Input.ClientId != p.ClientId)
        {
            var changed = Input.ClientId != Guid.Empty;
            Input.ClientId = p.ClientId;
            ModelState.Remove("Input.ClientId");
            if (changed) ModelState.AddModelError("Input.ClientId", "Este expediente conserva el cliente con el que se registró.");
        }

        await LoadListsAsync();
        await LoadContractItemsAsync(Input.ClientId, p.Id, Input.ContractIds);
        if (!await _db.Clients.AnyAsync(c => c.Id == Input.ClientId && !c.IsTemporaryLead))
            ModelState.AddModelError("Input.ClientId", "Selecciona un cliente registrado.");
        if (!await _db.EmployeeProfiles.AnyAsync(e => e.UserId == Input.ResponsibleUserId))
            ModelState.AddModelError("Input.ResponsibleUserId", "Selecciona el responsable del proyecto.");
        var selectedContracts = Input.ContractIds.Distinct().ToList();
        var available = _db.ClientServiceContracts.Where(c => c.ClientId == Input.ClientId
            && (c.ProjectId == null || c.ProjectId == p.Id) && selectedContracts.Contains(c.Id));
        if (selectedContracts.Count > 0 && await available.CountAsync() != selectedContracts.Count)
            ModelState.AddModelError("Input.ContractIds", "Selecciona contratos disponibles del cliente.");
        var sourceContracts = await _db.SolutionProposals.AsNoTracking()
            .Where(s => s.ClientServiceContractId != null
                && (s.ProjectId == p.Id || selectedContracts.Contains(s.ClientServiceContractId.Value)))
            .Select(s => new { s.ProjectId, ContractId = s.ClientServiceContractId!.Value })
            .ToListAsync();
        if (sourceContracts.Any(s => s.ProjectId != p.Id || !selectedContracts.Contains(s.ContractId) || p.ClientId != Input.ClientId))
            ModelState.AddModelError("Input.ContractIds", "Conserva el cliente y el contrato de origen del expediente firmado.");

        if (!ModelState.IsValid)
            return Page();

        var end = Input.EstimatedEndDate ?? Input.StartDate.AddDays(7);

        var startUtc = TimeUtil.UtcDateTime(Input.StartDate);
        var endUtc = TimeUtil.UtcDateTime(end);
        if (endUtc < startUtc)
        {
            Error = "La fecha estimada no puede ser menor al inicio.";
            return Page();
        }

        p.ClientId = Input.ClientId;
        p.AssignedUserId = Input.ResponsibleUserId;
        p.Title = (Input.Title ?? "").Trim();
        p.StartDate = startUtc;
        p.EstimatedEndDate = endUtc;
        p.Objective = (Input.Objective ?? "").Trim();
        p.Scope = (Input.Scope ?? "").Trim();
        p.ActivityDescription = (Input.Description ?? "").Trim();
        p.AccessNotes = (Input.AccessNotes ?? "").Trim();
        p.AdditionalComments = (Input.Comments ?? "").Trim();
        p.UpdatedAt = DateTime.UtcNow;

        if (selectedContracts.Count > 0)
        {
            var linked = await available.ExecuteUpdateAsync(update => update.SetProperty(c => c.ProjectId, (Guid?)p.Id));
            if (linked != selectedContracts.Count)
            {
                Error = "Un contrato cambió mientras guardabas. Actualiza la selección y vuelve a intentar.";
                return Page();
            }
        }
        await _db.ClientServiceContracts.Where(c => c.ProjectId == p.Id && !selectedContracts.Contains(c.Id))
            .ExecuteUpdateAsync(update => update.SetProperty(c => c.ProjectId, (Guid?)null));
        await _db.SaveChangesAsync();
        await transaction.CommitAsync();

        return RedirectToPage("/Projects/Workspace", new { id = p.Id });
    }

    public async Task<IActionResult> OnGetContractsAsync(Guid id, Guid clientId) =>
        new JsonResult(await ServiceOrderFormData.ContractsAsync(_db, clientId, id));

    private async Task<bool> IsClientLockedAsync(Guid id) =>
        await _db.Set<ProjectWorkspace>().AnyAsync(x => x.ProjectId == id)
        || await _db.ServiceOrders.AnyAsync(x => x.ProjectId == id)
        || await _db.SolutionProposals.AnyAsync(x => x.ProjectId == id);

    private async Task LoadListsAsync()
    {
        var clients = await _db.Clients.OrderBy(c => c.Name).ToListAsync();
        ClientItems = new SelectList(clients, "Id", "Name", Input.ClientId);

        var emps = await _db.EmployeeProfiles.OrderBy(e => e.FullName).ToListAsync();
        EmployeeItems = new SelectList(emps, "UserId", "FullName", Input.ResponsibleUserId);
    }

    private async Task LoadContractItemsAsync(Guid clientId, Guid projectId, List<Guid>? selectedIds = null)
    {
        var rows = await ServiceOrderFormData.ContractsAsync(_db, clientId, projectId);
        ContractItems = new MultiSelectList(rows, "Id", "Text", selectedIds ?? new List<Guid>());
    }
}
