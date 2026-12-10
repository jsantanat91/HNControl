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
public sealed class ProposalCreateModel(ApplicationDbContext db, IActionAccessService actions,
    UserManager<ApplicationUser> users, SolutionProposalWorkflow workflow, ZohoBooksEstimates zoho,
    ZohoClientContactSync clientSync) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid? SurveyId { get; set; }
    [BindProperty(SupportsGet = true)] public Guid? ClientId { get; set; }
    [BindProperty(SupportsGet = true)] public string? CustomerSearch { get; set; }
    [BindProperty] public Guid RequestId { get; set; }
    [BindProperty] public ZohoEstimateDraft Draft { get; set; } = new();
    [TempData] public string? ProposalCreateMessage { get; set; }
    [TempData] public string? ProposalCreateError { get; set; }

    public bool ZohoConfigured { get; private set; }
    public bool CanConfigure => AppRoles.IsGlobalAdmin(User);
    public LevantamientoSurvey? Survey { get; private set; }
    public Client? Customer { get; private set; }
    public bool Preliminary => Customer != null && SolutionProposalWorkflow.CanUsePreliminaryRfc(Customer.Rfc);
    public bool CanSynchronizeCustomer { get; private set; }
    public string? PreliminaryLinkError { get; private set; }
    public List<ClientOption> Clients { get; private set; } = [];
    public IReadOnlyList<ZohoEstimateCustomer> ZohoCustomers { get; private set; } = [];
    public List<IntakeOption> Intakes { get; private set; } = [];
    public record ClientOption(Guid Id, string Name, string Code);
    public record IntakeOption(Guid Id, string Reference, string Client, string Services);

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await SolutionProposalWorkflow.CanManageAsync(User, actions)) return Forbid();
        if (await LoadAsync(ct) is { } redirect) return redirect;
        if (Customer != null)
        {
            RequestId = Guid.NewGuid();
            Draft.Lines.Add(new() { Name = LevantamientoSurveyService.Clip(Survey?.Services, 160) });
            if (ZohoCustomers.Count == 1) Draft.CustomerId = ZohoCustomers[0].Id;
        }
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!await SolutionProposalWorkflow.CanManageAsync(User, actions)) return Forbid();
        if (!SurveyId.HasValue && !ClientId.HasValue) return RedirectToPage();
        var actor = users.GetUserId(User);
        if (ModelState.IsValid)
        {
            var (id, error) = await workflow.CreateAsync(ClientId, SurveyId, RequestId, Draft, actor, ct);
            if (id.HasValue)
            {
                if (error is null) ProposalCreateMessage = "Estimación disponible en Zoho Books. Puedes revisar el PDF desde el expediente.";
                else ProposalCreateError = error;
                return RedirectToPage("./ProposalDetail", new { id });
            }
            ModelState.AddModelError(string.Empty, error ?? "No se pudo preparar la estimación.");
        }
        else ModelState.AddModelError(string.Empty, "Revisa el cliente, las cantidades, los precios y la vigencia.");

        if (await LoadAsync(ct) is { } redirect) return redirect;
        if (RequestId == Guid.Empty || await db.SolutionProposals.AnyAsync(p => p.Id == RequestId
            && p.CreatedByUserId == actor && p.ZohoStatus == "rejected", ct))
        {
            RequestId = Guid.NewGuid();
            ModelState.Remove(nameof(RequestId));
        }
        if (Draft.Lines.Count == 0) Draft.Lines.Add(new());
        return Page();
    }

    private async Task<IActionResult?> LoadAsync(CancellationToken ct)
    {
        ZohoConfigured = await zoho.IsConfiguredAsync(ct);
        if (SurveyId is { } surveyId)
        {
            Survey = await db.LevantamientoSurveys.AsNoTracking().Include(x => x.Client)
                .SingleOrDefaultAsync(x => x.Id == surveyId, ct);
            if (Survey == null || (ClientId.HasValue && ClientId != Survey.ClientId)) return NotFound();
            var existing = await db.SolutionProposals.AsNoTracking()
                .Where(x => x.SurveyId == surveyId && x.VoidedAt == null)
                .Select(x => (Guid?)x.Id).SingleOrDefaultAsync(ct);
            if (existing.HasValue) return RedirectToPage("./ProposalDetail", new { id = existing });
            if (!SolutionProposalWorkflow.CanStart(Survey))
            {
                ProposalCreateError = "Selecciona una factibilidad viable de un cliente activo.";
                return RedirectToPage("./Proposals");
            }
            Customer = Survey.Client;
            ClientId = Survey.ClientId;
        }
        else if (ClientId is { } clientId)
        {
            Customer = await db.Clients.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == clientId && x.IsActive && !x.IsTemporaryLead, ct);
            if (Customer == null)
            {
                ProposalCreateError = "Selecciona un cliente activo de HN Control.";
                return RedirectToPage();
            }
        }
        else
        {
            Clients = await db.Clients.AsNoTracking().Where(x => x.IsActive && !x.IsTemporaryLead)
                .OrderBy(x => x.Name).ThenBy(x => x.ClientCode)
                .Select(x => new ClientOption(x.Id, x.Name, x.ClientCode)).ToListAsync(ct);
            Intakes = await db.LevantamientoSurveys.AsNoTracking()
                .Where(x => x.DecidedAt.HasValue && x.Client != null && x.Client.IsActive && !x.Client.IsTemporaryLead
                    && (x.Status == LevantamientoSurveyStatus.Feasible || x.Status == LevantamientoSurveyStatus.Quoted)
                    && x.ServiceOrderId == null && !db.SolutionProposals.Any(p => p.SurveyId == x.Id && p.VoidedAt == null))
                .OrderByDescending(x => x.DecidedAt).Take(150)
                .Select(x => new IntakeOption(x.Id, x.ExternalId, x.Client!.Name, x.Services)).ToListAsync(ct);
        }
        if (ZohoConfigured && Customer != null)
        {
            CanSynchronizeCustomer = await clientSync.CanManageAsync(User, Customer, ct);
            try { ZohoCustomers = await workflow.ListZohoCustomersAsync(Customer.Id, CustomerSearch, ct); }
            catch (InvalidOperationException ex)
            {
                if (Preliminary) PreliminaryLinkError = ex.Message;
                else ModelState.AddModelError(string.Empty, ex.Message);
            }
            if (Preliminary && ZohoCustomers is [var bound])
            {
                Draft.CustomerId = bound.Id;
                ModelState.Remove($"{nameof(Draft)}.{nameof(ZohoEstimateDraft.CustomerId)}");
            }
        }
        return null;
    }
}
