using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Pages.Sales;

[Authorize(Policy = "EmployeeOnly")]
public sealed class ProposalsModel(ApplicationDbContext db, IActionAccessService actions) : PageModel
{
    private const int PageSize = 30;
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    [BindProperty(SupportsGet = true)] public bool History { get; set; }
    [BindProperty(SupportsGet = true)] public Guid? ClientId { get; set; }
    [BindProperty(SupportsGet = true, Name = "p")] public int Number { get; set; } = 1;
    [TempData] public string? ProposalCreateError { get; set; }
    public int LastPage { get; set; }
    public bool CanManage { get; set; }
    public List<ProposalRow> Rows { get; set; } = [];
    public List<PendingRow> Pending { get; set; } = [];

    public sealed record ProposalRow(Guid Id, string Company, string Request, string Estimate, string ZohoStatus,
        DateTime? IssuedAt, DateTime? ClientSignedAt, DateTime? ProviderSignedAt, Guid? ContractId, Guid? ProjectId, DateTime? VoidedAt,
        bool IsPreliminary)
    {
        public string Stage => VoidedAt.HasValue ? "Sustituida" : ProjectId.HasValue ? "En proyecto" : ContractId.HasValue ? "En contratación"
            : ProviderSignedAt.HasValue && ClientSignedAt.HasValue ? "Firmada" : ClientSignedAt.HasValue ? "Pendiente firma HN"
            : IssuedAt.HasValue ? "Pendiente firma cliente" : "En preparación";
    }

    public sealed record PendingRow(Guid Id, string Company, string Request, string ExternalId);

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await SolutionProposalWorkflow.CanViewAsync(User, actions)) return Forbid();
        CanManage = await SolutionProposalWorkflow.CanManageAsync(User, actions);
        var term = LevantamientoSurveyService.Clip(Q, 120).ToLowerInvariant();
        var query = db.SolutionProposals.AsNoTracking().Where(x => History ? x.VoidedAt.HasValue : x.VoidedAt == null);
        var pending = db.LevantamientoSurveys.AsNoTracking().Where(x => x.DecidedAt.HasValue && x.Client != null && x.Client.IsActive && !x.Client.IsTemporaryLead
            && (x.Status == LevantamientoSurveyStatus.Feasible || x.Status == LevantamientoSurveyStatus.Quoted) && x.ServiceOrderId == null
            && !db.SolutionProposals.Any(p => p.SurveyId == x.Id && p.VoidedAt == null));
        if (ClientId is { } clientId)
        {
            query = query.Where(x => x.ClientId == clientId);
            pending = pending.Where(x => x.ClientId == clientId);
        }
        if (term.Length > 0)
        {
            query = query.Where(x => x.Client!.Name.ToLower().Contains(term) || x.EstimateNumber.ToLower().Contains(term)
                || x.ZohoEstimateId == term || (x.Survey != null && (x.Survey.Services.ToLower().Contains(term)
                    || x.Survey.ExternalId.ToLower().Contains(term))));
            pending = pending.Where(x => x.Company.ToLower().Contains(term) || x.ExternalId.ToLower().Contains(term)
                || x.Services.ToLower().Contains(term));
        }
        LastPage = Math.Max(1, (await query.CountAsync(ct) + PageSize - 1) / PageSize);
        Number = Math.Clamp(Number, 1, LastPage);
        Rows = await query.OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id).Skip((Number - 1) * PageSize).Take(PageSize)
            .Select(x => new ProposalRow(x.Id, x.Client!.Name, x.Survey == null ? "Estimación directa" : x.Survey.Services,
                x.EstimateNumber, x.ZohoStatus, x.SigningIssuedAt,
                x.ClientSignedAt, x.ProviderSignedAt, x.ClientServiceContractId, x.ProjectId, x.VoidedAt, x.IsPreliminary)).ToListAsync(ct);
        if (!History)
            Pending = await pending.OrderByDescending(x => x.DecidedAt).Take(20)
                .Select(x => new PendingRow(x.Id, x.Client!.Name, x.Services, x.ExternalId)).ToListAsync(ct);
        return Page();
    }

    public static string ZohoLabel(string status) => status switch
    {
        "draft" => "Borrador", "sent" => "Enviada", "accepted" => "Aceptada", "declined" => "Rechazada",
        "expired" => "Vencida", "invoiced" => "Facturada", "void" => "Anulada",
        "creating" => "Pendiente de sincronizar", "rejected" => "Creación rechazada", _ => status
    };
}
