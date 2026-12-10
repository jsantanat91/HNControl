using System.ComponentModel.DataAnnotations;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Pages.Sales;

[Authorize(Policy = "EmployeeOnly")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ZohoEstimatesModel(ApplicationDbContext db, IActionAccessService actions, ZohoBooksEstimates zoho,
    ZohoClientInvoiceLinks links) : PageModel
{
    [BindProperty(SupportsGet = true), StringLength(100)] public string? Search { get; set; }
    [BindProperty(SupportsGet = true)] public string? Status { get; set; }
    [BindProperty(SupportsGet = true)] public DateOnly? From { get; set; }
    [BindProperty(SupportsGet = true)] public DateOnly? Until { get; set; }
    [BindProperty(SupportsGet = true), Range(1, 2000)] public int PageNumber { get; set; } = 1;
    [BindProperty(SupportsGet = true)] public Guid? ClientId { get; set; }
    [BindProperty(SupportsGet = true), StringLength(32)] public string? CustomerId { get; set; }

    public bool Configured { get; private set; }
    public bool CanConfigure => AppRoles.IsGlobalAdmin(User);
    public bool CanManage { get; private set; }
    public bool CanCreateInvoice { get; private set; }
    public string? Error { get; private set; }
    public string? MatchError { get; private set; }
    public ZohoBooksEstimates.EstimatePage? Estimates { get; private set; }
    public IReadOnlyDictionary<string, ZohoClientInvoiceLinks.ClientLink> Clients { get; private set; } =
        new Dictionary<string, ZohoClientInvoiceLinks.ClientLink>();
    public IReadOnlyList<ZohoClientInvoiceLinks.Account> CustomerOptions { get; private set; } = [];
    private Dictionary<string, LocalProposal> _proposals = new(StringComparer.Ordinal);
    private HashSet<(string EstimateId, string? CustomerId)> _preliminary = [];
    private sealed record LocalProposal(Guid Id, string? CustomerId);

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await SolutionProposalWorkflow.CanViewAsync(User, actions)) return Forbid();
        CanManage = await SolutionProposalWorkflow.CanManageAsync(User, actions);
        CanCreateInvoice = CanConfigure || (await actions.HasActionAsync(User, AppActions.BillingViewAll)
            && await actions.HasActionAsync(User, AppActions.BillingManage));
        Configured = await zoho.IsConfiguredAsync(ct);
        if (!Configured) return Page();
        if (!ModelState.IsValid || From > Until
            || (!string.IsNullOrEmpty(Status) && !ZohoBooksEstimates.EstimateStatusFilters.Contains(Status)))
        {
            Error = "Revisa el texto, el estado y el intervalo de fechas.";
            return Page();
        }

        try
        {
            if (ClientId is { } clientId)
            {
                var accounts = await links.FindAccountsAsync(User, clientId, null, ct);
                if (accounts == null) return NotFound();
                CustomerOptions = accounts.Accounts;
                if (CustomerOptions.Count == 0)
                {
                    Error = "No se pudo verificar una cuenta de Zoho Books para este cliente.";
                    return Page();
                }
                if (string.IsNullOrEmpty(CustomerId) && CustomerOptions.Count == 1) CustomerId = CustomerOptions[0].Id;
                if (string.IsNullOrEmpty(CustomerId)) return Page();
                if (!CustomerOptions.Any(c => c.Id == CustomerId))
                {
                    Error = "Selecciona una cuenta de Zoho Books del cliente.";
                    return Page();
                }
            }
            Estimates = await zoho.ListEstimatesAsync(Search, Status, From, Until, PageNumber,
                ClientId.HasValue ? CustomerId : null, ct);
        }
        catch (InvalidOperationException ex)
        {
            Error = ex.Message;
            return Page();
        }

        var ids = Estimates.Rows.Select(r => r.Id).ToList();
        var references = Estimates.Rows.Where(r => r.Reference.StartsWith("HN-", StringComparison.Ordinal))
            .Select(r => r.Reference).ToList();
        var local = await db.SolutionProposals.AsNoTracking()
            .Where(p => (p.VoidedAt == null || p.IsPreliminary) && p.ZohoOrganizationId == Estimates.OrganizationId && p.ZohoDataCenter == Estimates.DataCenter
                && (ids.Contains(p.ZohoEstimateId) || references.Contains(p.ZohoEstimateId)))
            .Select(p => new { p.Id, p.ZohoCustomerId, p.ZohoEstimateId, p.VoidedAt, p.IsPreliminary }).ToListAsync(ct);
        _proposals = local.Where(p => p.VoidedAt == null)
            .ToDictionary(p => p.ZohoEstimateId, p => new LocalProposal(p.Id, p.ZohoCustomerId), StringComparer.Ordinal);
        _preliminary = local.Where(p => p.IsPreliminary).Select(p => (p.ZohoEstimateId, p.ZohoCustomerId)).ToHashSet();
        try { Clients = await links.MatchAsync(User, Estimates.Rows.Select(r => r.CustomerId), ct); }
        catch (InvalidOperationException ex) { MatchError = ex.Message; }
        return Page();
    }

    public async Task<IActionResult> OnGetPdfAsync(string estimateId, CancellationToken ct)
    {
        if (!await SolutionProposalWorkflow.CanViewAsync(User, actions)) return Forbid();
        if (!ZohoBooksCredentials.IsNumericId(estimateId)) return NotFound();
        try
        {
            var estimate = await zoho.GetAsync(estimateId, ct);
            var fileNumber = new string(estimate.Number.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').Take(80).ToArray());
            return File(estimate.PdfBytes, "application/pdf", $"estimacion-{(fileNumber.Length == 0 ? estimateId : fileNumber)}.pdf");
        }
        catch (InvalidOperationException ex) { return StatusCode(StatusCodes.Status502BadGateway, ex.Message); }
    }

    public Guid? ProposalId(ZohoBooksEstimates.EstimateSummary row)
    {
        if (_proposals.TryGetValue(row.Id, out var linked)
            && (string.IsNullOrEmpty(linked.CustomerId) || linked.CustomerId == row.CustomerId))
            return linked.Id;
        if (_proposals.TryGetValue(row.Reference, out var reserved) && reserved.CustomerId == row.CustomerId)
            return reserved.Id;
        return null;
    }

    public bool IsPreliminary(ZohoBooksEstimates.EstimateSummary row) =>
        _preliminary.Contains((row.Id, row.CustomerId)) || _preliminary.Contains((row.Reference, row.CustomerId));

    public static string StatusClass(string status) => status switch
    {
        "accepted" or "invoiced" => "zb-pill-ok",
        "declined" or "expired" => "zb-pill-issue",
        "draft" => "zb-pill-wait",
        _ => ""
    };
}
