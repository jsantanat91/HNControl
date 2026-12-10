using System.ComponentModel.DataAnnotations;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Pages.Sales;

[Authorize(Policy = "EmployeeOnly")]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class ProposalDetailModel(ApplicationDbContext db, IActionAccessService actions, UserManager<ApplicationUser> users,
    SolutionProposalWorkflow workflow, ZohoBooksEstimates zoho) : PageModel
{
    public SolutionProposal? Proposal { get; set; }
    public LevantamientoSurvey? Survey { get; private set; }
    public Client? Customer { get; private set; }
    public bool CanManage { get; set; }
    public bool CanCreateInvoice { get; private set; }
    public bool ZohoConfigured { get; private set; }
    public bool ContractSigned { get; set; }
    public bool CanStartProject => AppRoles.IsGlobalAdmin(User);
    public List<Revision> Revisions { get; set; } = [];
    [BindProperty(SupportsGet = true), MaxLength(32)] public string? EstimateId { get; set; }
    [TempData] public string? Message { get; set; }
    [TempData] public string? Error { get; set; }
    [TempData] public string? ProposalCreateMessage { get; set; }
    [TempData] public string? ProposalCreateError { get; set; }
    public ClientContactRoute? EstimateRecipients { get; private set; }

    public sealed record Revision(Guid Id, string Number, DateTime Date, string? Reason);

    public async Task<IActionResult> OnGetAsync(Guid? id, Guid? surveyId, Guid? clientId, CancellationToken ct)
    {
        if (!await SolutionProposalWorkflow.CanViewAsync(User, actions)) return Forbid();
        CanManage = await SolutionProposalWorkflow.CanManageAsync(User, actions);
        ZohoConfigured = CanManage && await zoho.IsConfiguredAsync(ct);
        if (id.HasValue)
        {
            Proposal = await db.SolutionProposals.AsNoTracking()
                .Include(x => x.Survey).Include(x => x.Client).SingleOrDefaultAsync(x => x.Id == id, ct);
            if (Proposal == null) return NotFound();
            Survey = Proposal.Survey;
            Customer = Proposal.Client;
            CanCreateInvoice = !Proposal.IsPreliminary && Proposal.HasZohoEstimate && Proposal.ZohoStatus == "accepted" && Proposal.VoidedAt == null
                && Customer is { IsActive: true, IsTemporaryLead: false }
                && (CanStartProject || (await actions.HasActionAsync(User, AppActions.BillingViewAll)
                    && await actions.HasActionAsync(User, AppActions.BillingManage)));
            ContractSigned = await ProposalSigningService.HasSignedContractAsync(db, Proposal);
            if (CanManage && Proposal.VoidedAt == null)
                EstimateRecipients = await workflow.GetZohoRecipientsAsync(Proposal.Id, ct);
        }
        else if (surveyId.HasValue)
        {
            var survey = await db.LevantamientoSurveys.AsNoTracking().Include(x => x.Client).FirstOrDefaultAsync(x => x.Id == surveyId, ct);
            if (survey == null) return NotFound();
            var active = await db.SolutionProposals.Where(x => x.SurveyId == survey.Id && x.VoidedAt == null)
                .Select(x => (Guid?)x.Id).SingleOrDefaultAsync(ct);
            if (active.HasValue) return RedirectToPage(new { id = active });
            Survey = survey;
            Customer = survey.Client;
        }
        else if (clientId.HasValue && CanManage)
        {
            Customer = await db.Clients.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == clientId && x.IsActive && !x.IsTemporaryLead, ct);
            if (Customer == null) return NotFound();
        }
        else return NotFound();

        if (Survey != null)
            Revisions = await db.SolutionProposals.AsNoTracking()
                .Where(x => x.SurveyId == Survey.Id && x.VoidedAt.HasValue)
                .OrderByDescending(x => x.VoidedAt)
                .Select(x => new Revision(x.Id, x.EstimateNumber, x.VoidedAt!.Value, x.VoidReason)).ToListAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnGetPdfAsync(Guid id, CancellationToken ct)
    {
        if (!await SolutionProposalWorkflow.CanViewAsync(User, actions)) return Forbid();
        var pdf = await db.SolutionProposals.AsNoTracking().Where(x => x.Id == id)
            .Select(x => new { x.PdfBytes, x.EstimateNumber }).SingleOrDefaultAsync(ct);
        if (pdf?.PdfBytes is not { Length: > 0 }) return NotFound();
        var number = new string(pdf.EstimateNumber.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').ToArray());
        return File(pdf.PdfBytes, "application/pdf", $"Estimacion-Zoho-{number}.pdf");
    }

    public async Task<IActionResult> OnPostLinkAsync(Guid? surveyId, Guid? clientId, CancellationToken ct)
    {
        if (!await SolutionProposalWorkflow.CanManageAsync(User, actions)) return Forbid();
        if (!ModelState.IsValid) { Error = "Revisa el ID de la estimación."; return RedirectToPage(new { surveyId, clientId }); }
        var (id, error) = await workflow.LinkAsync(clientId, surveyId, EstimateId ?? "", users.GetUserId(User), ct);
        if (!id.HasValue) { Error = error; return RedirectToPage(new { surveyId, clientId, estimateId = EstimateId }); }
        if (error == null) Message = "Estimación ligada. Confirma el cliente y revisa el PDF antes de solicitar firmas.";
        else Error = error;
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostSyncAsync(Guid id, CancellationToken ct)
    {
        if (!await SolutionProposalWorkflow.CanManageAsync(User, actions)) return Forbid();
        Error = await workflow.SyncAsync(id, ct);
        if (Error == null) Message = "Propuesta sincronizada con Zoho Books.";
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostSendAsync(Guid id, CancellationToken ct)
    {
        if (!await SolutionProposalWorkflow.CanManageAsync(User, actions)) return Forbid();
        Error = await workflow.SendAsync(id, users.GetUserId(User), ct);
        if (Error is null) Message = "Zoho Books confirmó el envío de la estimación.";
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostVoidAsync(Guid id, string? reason, CancellationToken ct)
    {
        if (!await SolutionProposalWorkflow.CanManageAsync(User, actions)) return Forbid();
        Error = await workflow.VoidAsync(id, reason, users.GetUserId(User), ct);
        if (Error == null) Message = "Propuesta archivada. Sus ligas ya no permiten firmar.";
        return RedirectToPage(new { id });
    }
}
