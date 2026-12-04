using System.ComponentModel.DataAnnotations;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using System.Data.Common;

namespace HNControl.Web.Pages.Projects;

[Authorize(Roles = AppRoles.Admin + "," + AppRoles.SuperAdmin)]
public class CreateModel : PageModel
{
    private readonly ApplicationDbContext _db;

    public CreateModel(ApplicationDbContext db) => _db = db;

    public SelectList ClientItems { get; set; } = default!;
    public SelectList EmployeeItems { get; set; } = default!;
    public MultiSelectList ContractItems { get; set; } = default!;

    [BindProperty] public InputModel Input { get; set; } = new();
    [BindProperty(SupportsGet = true)] public Guid? ProposalId { get; set; }
    public string? ProposalNumber { get; private set; }

    public string? Info { get; set; }
    public string? Error { get; set; }

    public class InputModel
    {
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

        public string Description { get; set; } = "";
        public string AccessNotes { get; set; } = "";
        public string Comments { get; set; } = "";
        public List<Guid> ContractIds { get; set; } = new();

        [MaxLength(200)]
        public string InitialActivityAssignedTo { get; set; } = "";
        [MaxLength(1000)]
        public string InitialActivityDescription { get; set; } = "";
        [Range(1, 365)]
        public int? InitialActivityDays { get; set; }
    }

    public async Task<IActionResult> OnGetAsync(Guid? clientId = null)
    {
        if (clientId.HasValue)
            Input.ClientId = clientId.Value;
        if (ProposalId.HasValue)
        {
            var (source, response) = await ResolveProposalAsync();
            if (response != null) return response;
            ProposalNumber = source!.EstimateNumber;
            Input.ClientId = source.ClientId;
            Input.ContractIds = [source.ClientServiceContractId!.Value];
            Input.Title = source.ClientServiceContract!.Label;
        }
        await LoadListsAsync();
        await LoadContractItemsAsync(Input.ClientId, Input.ContractIds);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        SolutionProposal? sourceProposal = null;
        if (ProposalId.HasValue)
        {
            var (source, response) = await ResolveProposalAsync();
            if (response != null) return response;
            sourceProposal = source!;
            ProposalNumber = sourceProposal.EstimateNumber;
            // El expediente de origen fija tanto el cliente como el único contrato del alta.
            Input.ClientId = sourceProposal.ClientId;
            Input.ContractIds = [sourceProposal.ClientServiceContractId!.Value];
            ModelState.Remove("Input.ClientId");
            ModelState.Remove("Input.ContractIds");
        }
        await LoadListsAsync();
        await LoadContractItemsAsync(Input.ClientId, Input.ContractIds);
        if (!await _db.Clients.AnyAsync(c => c.Id == Input.ClientId && !c.IsTemporaryLead))
            ModelState.AddModelError("Input.ClientId", "Selecciona un cliente registrado.");
        var selectedContracts = Input.ContractIds.Distinct().ToList();
        if (await _db.ClientServiceContracts.CountAsync(c => c.ClientId == Input.ClientId && selectedContracts.Contains(c.Id)) != selectedContracts.Count)
            ModelState.AddModelError("Input.ContractIds", "Selecciona únicamente contratos del cliente indicado.");
        if (sourceProposal == null && selectedContracts.Count > 0 && await _db.SolutionProposals.AnyAsync(x =>
            x.ClientServiceContractId != null && selectedContracts.Contains(x.ClientServiceContractId.Value)))
            ModelState.AddModelError("Input.ContractIds", "Los contratos que vienen de una propuesta deben iniciar su proyecto desde el expediente de la propuesta.");


        if (string.IsNullOrWhiteSpace(Input.Title))
            ModelState.AddModelError("Input.Title", "El nombre del proyecto es requerido.");

        if (!ModelState.IsValid)
        {
            Error = "No se pudo guardar. Revisa los campos señalados.";
            return Page();
        }

        var end = Input.EstimatedEndDate ?? Input.StartDate.AddDays(7);

        var startUtc = TimeUtil.UtcDateTime(Input.StartDate);
        var endUtc = TimeUtil.UtcDateTime(end);

        if (endUtc < startUtc)
        {
            Error = "La fecha estimada no puede ser menor al inicio.";
            return Page();
        }

        var p = new Project
        {
            ClientId = Input.ClientId,
            AssignedUserId = Input.ResponsibleUserId,
            Title = (Input.Title ?? "").Trim(),

            StartDate = startUtc,
            EstimatedEndDate = endUtc,

            Objective = (Input.Objective ?? "").Trim(),
            Scope = (Input.Scope ?? "").Trim(),

            ActivityDescription = (Input.Description ?? "").Trim(),
            AdditionalComments = (Input.Comments ?? "").Trim(),
            AccessNotes = (Input.AccessNotes ?? "").Trim(),

            Status = ProjectStatus.Open,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        try
        {
            _db.Projects.Add(p);
            if (sourceProposal != null)
            {
                sourceProposal.Project = p;
                sourceProposal.ClientServiceContract!.Project = p;
                sourceProposal.ClientServiceContract.UpdatedAt = DateTime.UtcNow;
                sourceProposal.UpdatedAt = DateTime.UtcNow;
            }
            await _db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException) when (sourceProposal != null)
        {
            TempData["Error"] = "La propuesta cambió mientras preparabas el proyecto. Consulta su estado antes de reintentar.";
            return RedirectToPage("/Sales/ProposalSigning", new { id = sourceProposal.Id });
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            Error = $"No se pudo crear el proyecto por esquema de base de datos ({pg.SqlState}): {pg.MessageText}";
            return Page();
        }
        catch (Exception ex)
        {
            Error = $"No se pudo crear el proyecto: {ex.Message}";
            return Page();
        }

        if (!string.IsNullOrWhiteSpace(Input.InitialActivityDescription))
        {
            try
            {
                var assignedTo = string.IsNullOrWhiteSpace(Input.InitialActivityAssignedTo)
                    ? (await _db.EmployeeProfiles.AsNoTracking().Where(x => x.UserId == Input.ResponsibleUserId).Select(x => x.FullName).FirstOrDefaultAsync() ?? Input.ResponsibleUserId)
                    : Input.InitialActivityAssignedTo.Trim();

                await InsertInitialActivityCompatAsync(
                    p.Id,
                    assignedTo,
                    Input.ResponsibleUserId,
                    Input.InitialActivityDescription.Trim(),
                    Math.Max(1, Input.InitialActivityDays ?? 1));
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg && pg.SqlState == "42703")
            {
                Error = "Proyecto creado, pero la actividad inicial no se guardo por columna faltante en ProjectActivities.";
            }
            catch
            {
                Error = "Proyecto creado, pero la actividad inicial no se guardo por incompatibilidad de esquema en ProjectActivities.";
            }
        }

        if (sourceProposal != null) return RedirectToPage("/Projects/Workspace", new { id = p.Id });

        try
        {
            await AssignContractsAsync(p.Id, Input.ClientId, Input.ContractIds);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException pg)
        {
            TempData["ProjectWarning"] = $"Proyecto creado, pero no se pudieron ligar contratos ({pg.SqlState}): {pg.MessageText}";
        }
        catch (Exception ex)
        {
            TempData["ProjectWarning"] = $"Proyecto creado, pero no se pudieron ligar contratos: {ex.Message}";
        }

        // Evita depender del nombre interno de Razor Pages; al crear, volvemos al listado público del módulo.
        return LocalRedirect("/Projects");
    }

    private async Task<(SolutionProposal? Proposal, IActionResult? Response)> ResolveProposalAsync()
    {
        if (!AppRoles.IsGlobalAdmin(User)) return (null, Forbid());
        var proposal = await _db.SolutionProposals.Include(x => x.ClientServiceContract)
            .SingleOrDefaultAsync(x => x.Id == ProposalId);
        if (proposal == null) return (null, NotFound());
        if (!ProposalSigningService.CanCreateContract(proposal) || !await ProposalSigningService.HasSignedContractAsync(_db, proposal)
            || proposal.ClientServiceContract == null || proposal.ClientServiceContract.ClientId != proposal.ClientId)
            return (null, BadRequest("Completa la firma de ambas partes en la propuesta y el contrato antes de preparar el proyecto."));
        if (proposal.ProjectId.HasValue)
            return (null, RedirectToPage("/Projects/Workspace", new { id = proposal.ProjectId }));
        if (proposal.ClientServiceContract.ProjectId.HasValue)
            return (null, BadRequest("El contrato ya está vinculado a un proyecto. Revisa el expediente antes de continuar."));
        return (proposal, null);
    }

    public async Task<IActionResult> OnGetContractsAsync(Guid clientId) =>
        new JsonResult(await ServiceOrderFormData.ContractsAsync(_db, clientId, null));

    private async Task LoadListsAsync(Guid? selectedClientId = null)
    {
        var clients = await _db.Clients
            .AsNoTracking()
            .Where(c => c.IsActive && !c.IsTemporaryLead)
            .OrderBy(c => c.Name)
            .ToListAsync();
        ClientItems = new SelectList(
            clients,
            "Id",
            "Name",
            selectedClientId ?? (Input.ClientId == Guid.Empty ? null : Input.ClientId));

        var emps = await _db.EmployeeProfiles.OrderBy(e => e.FullName).ToListAsync();
        EmployeeItems = new SelectList(
            emps,
            "UserId",
            "FullName",
            string.IsNullOrWhiteSpace(Input.ResponsibleUserId) ? null : Input.ResponsibleUserId);
    }

    private async Task LoadContractItemsAsync(Guid clientId, List<Guid>? selectedIds = null)
    {
        var rows = await ServiceOrderFormData.ContractsAsync(_db, clientId, null);
        ContractItems = new MultiSelectList(rows, "Id", "Text", selectedIds ?? new List<Guid>());
    }

    private async Task AssignContractsAsync(Guid projectId, Guid clientId, List<Guid>? selectedIds)
    {
        selectedIds ??= new List<Guid>();
        var selected = selectedIds.Distinct().ToHashSet();

        var clientContracts = await _db.ClientServiceContracts
            .Where(c => c.ClientId == clientId)
            .ToListAsync();

        foreach (var c in clientContracts)
        {
            if (selected.Contains(c.Id))
                c.ProjectId = projectId;
            else if (c.ProjectId == projectId)
                c.ProjectId = null;
        }

        await _db.SaveChangesAsync();
    }

    private async Task InsertInitialActivityCompatAsync(Guid projectId, string assignedToName, string assignedToUserId, string description, int plannedHours)
    {
        await using var conn = _db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync();

        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var colsCmd = conn.CreateCommand())
        {
            colsCmd.CommandText = """
                SELECT column_name
                FROM information_schema.columns
                WHERE table_schema = 'public'
                  AND table_name IN ('ProjectActivities','projectactivities');
                """;
            await using var rd = await colsCmd.ExecuteReaderAsync();
            while (await rd.ReadAsync())
            {
                if (!rd.IsDBNull(0))
                    cols.Add(rd.GetString(0));
            }
        }

        var insertCols = new List<string> { "\"Id\"", "\"ProjectId\"", "\"AssignedToName\"", "\"Description\"", "\"PlannedDays\"", "\"SortOrder\"", "\"CreatedAt\"" };
        var insertVals = new List<string> { "@id", "@projectId", "@assignedToName", "@description", "@plannedDays", "@sortOrder", "@createdAt" };

        if (cols.Contains("AssignedToUserId")) { insertCols.Add("\"AssignedToUserId\""); insertVals.Add("@assignedToUserId"); }
        if (cols.Contains("DurationUnit")) { insertCols.Add("\"DurationUnit\""); insertVals.Add("@durationUnit"); }
        if (cols.Contains("DurationValue")) { insertCols.Add("\"DurationValue\""); insertVals.Add("@durationValue"); }
        if (cols.Contains("IsCompleted")) { insertCols.Add("\"IsCompleted\""); insertVals.Add("@isCompleted"); }
        if (cols.Contains("CompletedAtUtc")) { insertCols.Add("\"CompletedAtUtc\""); insertVals.Add("@completedAtUtc"); }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            INSERT INTO public."ProjectActivities" ({string.Join(", ", insertCols)})
            VALUES ({string.Join(", ", insertVals)});
            """;

        AddParam(cmd, "id", Guid.NewGuid());
        AddParam(cmd, "projectId", projectId);
        AddParam(cmd, "assignedToName", assignedToName);
        AddParam(cmd, "description", description);
        AddParam(cmd, "plannedDays", plannedHours);
        AddParam(cmd, "sortOrder", 1);
        AddParam(cmd, "createdAt", DateTime.UtcNow);
        if (cols.Contains("AssignedToUserId")) AddParam(cmd, "assignedToUserId", assignedToUserId);
        if (cols.Contains("DurationUnit")) AddParam(cmd, "durationUnit", "hours");
        if (cols.Contains("DurationValue")) AddParam(cmd, "durationValue", plannedHours);
        if (cols.Contains("IsCompleted")) AddParam(cmd, "isCompleted", false);
        if (cols.Contains("CompletedAtUtc")) AddParam(cmd, "completedAtUtc", DBNull.Value);

        await cmd.ExecuteNonQueryAsync();
    }

    private static void AddParam(DbCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }

    private async Task<bool> HasProjectActivityColumnAsync(string column)
    {
        await using var conn = _db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open)
            await conn.OpenAsync();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT EXISTS (
                SELECT 1
                FROM information_schema.columns
                WHERE table_schema = 'public'
                  AND table_name = 'ProjectActivities'
                  AND column_name = @column
            );
            """;
        var p = cmd.CreateParameter();
        p.ParameterName = "@column";
        p.Value = column;
        cmd.Parameters.Add(p);

        var result = await cmd.ExecuteScalarAsync();
        return result is bool b && b;
    }
}


