using System.Globalization;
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
public sealed class OperationsModel(ApplicationDbContext db, SgsiOperationsService operations,
    InternalDocumentWorkflow documents, SupportTicketsApi support) : PageModel
{
    private const int PageSize = 16;
    public sealed record Option(string Id, string Label);
    public sealed record ListingRow(Guid Id, SgsiOperationKind Kind, SgsiOperationStatus Status, string Title, string Owner, DateOnly DueOn);

    [BindProperty] public SgsiOperationInput Input { get; set; } = new();
    [BindProperty] public Guid RequestId { get; set; }
    [TempData] public string? Notice { get; set; }
    [TempData] public string? Error { get; set; }
    public SgsiOperationAccess Access { get; private set; } = new(false, false, false, false);
    public SgsiOperationKind? Kind { get; private set; }
    public SgsiOperationStatus? Status { get; private set; }
    public string? Search { get; private set; }
    public int CurrentPage { get; private set; } = 1;
    public int Total { get; private set; }
    public int PageCount => Math.Max(1, (int)Math.Ceiling(Total / (decimal)PageSize));
    public DateOnly Today => DateOnly.FromDateTime(AppTime.Today);
    public bool Editing { get; private set; }
    public bool SupportConfigured => support.IsConfigured;
    public SgsiOperation? Selected { get; private set; }
    public IEnumerable<SgsiOperationKind> Kinds => Enum.GetValues<SgsiOperationKind>().Where(Access.Allows);
    public IReadOnlyList<ListingRow> Rows { get; private set; } = [];
    public IReadOnlyList<Option> Owners { get; private set; } = [];
    public IReadOnlyList<Option> Clients { get; private set; } = [];
    public IReadOnlyList<Option> Related { get; private set; } = [];
    public IReadOnlyList<InternalDocumentReference> Evidence { get; private set; } = [];
    public IReadOnlyList<SgsiOperationEvent> History { get; private set; } = [];
    public InternalDocumentReference? SelectedEvidence { get; private set; }
    public Option? Source { get; private set; }
    public string? SelectedFolio { get; private set; }

    public async Task<IActionResult> OnGetAsync(Guid? id, SgsiOperationKind? kind, SgsiOperationStatus? status, string? q,
        int? pageNumber, bool create, bool edit, CancellationToken ct)
    {
        Access = await operations.AccessAsync(User);
        if (!Access.View) return Forbid();
        if (kind is { } requested && (!Enum.IsDefined(requested) || !Access.Allows(requested))) return NotFound();
        if (id is { } selected)
        {
            var result = await LoadItemAsync(selected, edit, false, ct);
            if (result != null) return result;
        }
        else if (create)
        {
            if (!Access.Edit) return Forbid();
            Editing = true;
            Input.Kind = kind ?? SgsiOperationKind.ProductionChange;
            Input.DueOn = Today;
            RequestId = Guid.NewGuid();
            await LoadEditorAsync(ct);
        }
        else
        {
            Kind = kind;
            Status = status;
            Search = LevantamientoSurveyService.Clip(q?.Trim(), 100);
            await LoadListAsync(pageNumber ?? 1, ct);
        }
        return Page();
    }

    public async Task<IActionResult> OnPostSaveAsync(Guid? id, int revision, CancellationToken ct)
    {
        Access = await operations.AccessAsync(User);
        if (!Access.Edit || !Access.Allows(Input.Kind)) return Forbid();
        if (ModelState.IsValid)
        {
            var result = await operations.SaveAsync(id, RequestId, revision, Input, User, ct);
            switch (result.Code)
            {
                case SgsiOperationResultCode.Saved:
                    Notice = result.Message;
                    return RedirectToPage(new { id = result.Id });
                case SgsiOperationResultCode.Forbidden:
                    return Forbid();
                case SgsiOperationResultCode.NotFound:
                    return NotFound();
                case SgsiOperationResultCode.Conflict:
                    Error = result.Message;
                    return id.HasValue ? RedirectToPage(new { id }) : RedirectToPage(new { kind = Input.Kind, create = true });
                default:
                    ModelState.AddModelError(string.Empty, result.Message);
                    break;
            }
        }

        if (id is { } selected)
        {
            var load = await LoadItemAsync(selected, true, true, ct);
            if (load != null) return load;
        }
        else
        {
            if (!Enum.IsDefined(Input.Kind)) return BadRequest();
            Editing = true;
            await LoadEditorAsync(ct);
        }
        return Page();
    }

    public async Task<IActionResult> OnPostTransitionAsync(Guid id, int revision, string? transition,
        string? note, SgsiOperationOutcome? outcome, CancellationToken ct)
    {
        if (transition is not ("submit" or "return" or "approve" or "close")) return BadRequest();
        var result = await operations.TransitionAsync(id, revision, transition, note, outcome, User, ct);
        if (result.Code == SgsiOperationResultCode.Forbidden) return Forbid();
        if (result.Code == SgsiOperationResultCode.NotFound) return NotFound();
        if (result.Code == SgsiOperationResultCode.Saved) Notice = result.Message;
        else Error = result.Message;
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnGetSupportFoliosAsync(Guid clientId, int pageNumber, CancellationToken ct)
    {
        Access = await operations.AccessAsync(User);
        if (!Access.Edit || !Access.Allows(SgsiOperationKind.Incident)) return Forbid();
        if (pageNumber is < 1 or > 100000 || !await db.Clients.AsNoTracking()
                .AnyAsync(x => x.Id == clientId && !x.IsTemporaryLead, ct)) return NotFound();
        try
        {
            var response = await support.ListAsync(clientId, pageNumber, null, ct);
            return new JsonResult(new
            {
                page = response.Pagination.Page,
                pages = response.Pagination.TotalPages,
                folios = response.Tickets.Select(x => new { id = x.Id.ToString(CultureInfo.InvariantCulture), number = x.Number })
            });
        }
        catch (SupportTicketsException ex)
        {
            return new JsonResult(new { error = ex.Message }) { StatusCode = ex.NotFound ? 404 : 502 };
        }
    }

    private async Task LoadListAsync(int page, CancellationToken ct)
    {
        var query = operations.Visible(Access);
        if (Kind is { } kind) query = query.Where(x => x.Kind == kind);
        if (Status is { } status) query = query.Where(x => x.Status == status);
        if (!string.IsNullOrWhiteSpace(Search))
        {
            var term = Search.ToLowerInvariant();
            query = query.Where(x => x.Title.ToLower().Contains(term) || x.Owner.ToLower().Contains(term));
        }
        Total = await query.CountAsync(ct);
        CurrentPage = Math.Clamp(page, 1, PageCount);
        Rows = await query.OrderByDescending(x => x.UpdatedAt).ThenBy(x => x.Id)
            .Skip((CurrentPage - 1) * PageSize).Take(PageSize)
            .Select(x => new ListingRow(x.Id, x.Kind, x.Status, x.Title, x.Owner, x.DueOn)).ToListAsync(ct);
    }

    private async Task<IActionResult?> LoadItemAsync(Guid id, bool edit, bool keepInput, CancellationToken ct)
    {
        Selected = await operations.Visible(Access).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (Selected is not { } item) return NotFound();
        Kind = item.Kind;
        if (edit && !Access.Edit) return Forbid();
        Editing = edit && item.Status == SgsiOperationStatus.Open;
        if (!keepInput || !Editing)
        {
            if (keepInput || (edit && !Editing)) ModelState.Clear();
            Input = new()
            {
                Kind = item.Kind, Title = item.Title, Description = item.Description, OwnerId = item.OwnerId, DueOn = item.DueOn,
                RelatedOperationId = item.RelatedOperationId, ClientId = item.ClientId,
                SupportTicketId = item.SupportTicketId, EvidenceRevisionId = item.EvidenceRevisionId, Details = item.ReadDetails()
            };
        }
        SelectedEvidence = item.EvidenceRevisionId is { } evidence
            ? await documents.FindPublishedReferenceAsync(User, evidence, ct) : null;
        if (item.RelatedOperationId is { } relatedId)
        {
            var related = await operations.Visible(Access).Where(x => x.Id == relatedId).Select(x => x.Title).SingleOrDefaultAsync(ct);
            if (related != null) Source = new(relatedId.ToString(), related);
        }
        History = await db.Set<SgsiOperationEvent>().AsNoTracking().Where(x => x.OperationId == id)
            .OrderByDescending(x => x.Revision).ToListAsync(ct);
        if (Editing)
        {
            Input.Kind = item.Kind;
            if (Source == null && Input.RelatedOperationId == item.RelatedOperationId) Input.RelatedOperationId = null;
            if (SelectedEvidence == null && Input.EvidenceRevisionId == item.EvidenceRevisionId) Input.EvidenceRevisionId = null;
            await LoadEditorAsync(ct);
        }
        return null;
    }

    private async Task LoadEditorAsync(CancellationToken ct)
    {
        Owners = await db.EmployeeProfiles.AsNoTracking().Where(x => x.IsActive).OrderBy(x => x.FullName)
            .Select(x => new Option(x.UserId, x.FullName ?? x.Email ?? x.UserId)).ToListAsync(ct);
        Evidence = await documents.ListPublishedReferencesAsync(User, ct);
        if (SelectedEvidence is { } current && !Evidence.Any(x => x.RevisionId == current.RevisionId))
            Evidence = [current, .. Evidence];

        if (Input.Kind == SgsiOperationKind.CorrectiveAction)
        {
            var related = await operations.Visible(Access).Where(x => x.Kind != SgsiOperationKind.CorrectiveAction)
                .OrderByDescending(x => x.UpdatedAt).Select(x => new { x.Id, x.Title }).Take(100).ToListAsync(ct);
            Related = related.Select(x => new Option(x.Id.ToString(), x.Title)).ToList();
            if (Source is { } source && !Related.Any(x => x.Id == source.Id)) Related = [source, .. Related];
        }
        if (Input.Kind != SgsiOperationKind.Incident) return;
        Clients = await db.Clients.AsNoTracking().Where(x => !x.IsTemporaryLead).OrderBy(x => x.Name)
            .Select(x => new Option(x.Id.ToString(), x.ClientCode == null || x.ClientCode == "" ? x.Name : x.ClientCode + " · " + x.Name))
            .ToListAsync(ct);
        if (Selected?.ClientId == Input.ClientId && Selected?.SupportTicketId == Input.SupportTicketId)
            SelectedFolio = Selected?.SupportFolio;
        else if (Input.ClientId is { } clientId && Input.SupportTicketId is { } ticketId && Input.SupportPage is >= 1 and <= 100000
            && Clients.Any(x => x.Id == clientId.ToString()))
        {
            try
            {
                var response = await support.ListAsync(clientId, Input.SupportPage, null, ct);
                SelectedFolio = response.Tickets.FirstOrDefault(x => x.Id == ticketId)?.Number;
            }
            catch (SupportTicketsException) { }
        }
    }

    public static string KindLabel(SgsiOperationKind kind) => kind switch
    {
        SgsiOperationKind.Incident => "Incidentes de seguridad",
        SgsiOperationKind.ProductionChange => "Cambios de producción",
        SgsiOperationKind.Continuity => "Continuidad y restauración",
        SgsiOperationKind.AccessReview => "Revisiones de acceso",
        SgsiOperationKind.InternalAudit => "Auditorías internas",
        SgsiOperationKind.ManagementReview => "Revisiones de dirección",
        SgsiOperationKind.CorrectiveAction => "Acciones correctivas",
        _ => "Expediente"
    };

    public static string StatusLabel(SgsiOperationStatus status) => status switch
    {
        SgsiOperationStatus.Open => "Borrador",
        SgsiOperationStatus.InReview => "En revisión",
        SgsiOperationStatus.Approved => "Aprobado",
        SgsiOperationStatus.Closed => "Cerrado",
        _ => "—"
    };

    public static string OutcomeLabel(SgsiOperationOutcome outcome) => outcome switch
    {
        SgsiOperationOutcome.Completed => "Completado",
        SgsiOperationOutcome.WithFindings => "Con hallazgos",
        SgsiOperationOutcome.Reverted => "Revertido",
        SgsiOperationOutcome.Cancelled => "Cancelado",
        SgsiOperationOutcome.Failed => "Fallido",
        _ => "—"
    };

    public static string EventLabel(string action) => action switch
    {
        "created" => "Alta del expediente", "updated" => "Edición", "submit" => "Envío a revisión",
        "return" => "Devuelto para ajustes", "approve" => "Aprobación de cambio", "close" => "Cierre", _ => action
    };
}
