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
    UserManager<ApplicationUser> users, SolutionProposalWorkflow workflow, ZohoBooksEstimates zoho) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid? SurveyId { get; set; }
    [BindProperty(SupportsGet = true)] public Guid? ClientId { get; set; }
    [BindProperty(SupportsGet = true)] public string? CustomerSearch { get; set; }
    [BindProperty] public ZohoEstimateDraft Draft { get; set; } = new();
    [TempData] public string? ProposalCreateMessage { get; set; }
    [TempData] public string? ProposalCreateError { get; set; }

    public bool ZohoConfigured { get; private set; }
    public bool CanConfigure => AppRoles.IsGlobalAdmin(User);
    public LevantamientoSurvey? Survey { get; private set; }
    public IReadOnlyList<ZohoEstimateCustomer> ZohoCustomers { get; private set; } = [];
    public List<IntakeOption> Intakes { get; private set; } = [];
    public record IntakeOption(Guid Id, string Reference, string Client, string Services);

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await SolutionProposalWorkflow.CanManageAsync(User, actions)) return Forbid();
        if (await LoadAsync(ct) is { } redirect) return redirect;
        if (Survey is { } survey)
        {
            Draft.Lines.Add(new() { Name = LevantamientoSurveyService.Clip(survey.Services, 160) });
            var email = ClientCommunicationTemplates.Recipient(survey.Client!);
            var exact = ZohoCustomers.Where(x => string.Equals(x.Email, email, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (ClientCommunicationTemplates.IsEmail(email) && exact.Length == 1)
                Draft.CustomerId = exact[0].Id;
        }
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!await SolutionProposalWorkflow.CanManageAsync(User, actions)) return Forbid();
        if (!SurveyId.HasValue) return RedirectToPage();
        if (ModelState.IsValid)
        {
            var (id, error) = await workflow.CreateAsync(SurveyId.Value, Draft, users.GetUserId(User), ct);
            if (id.HasValue)
            {
                if (error is null) ProposalCreateMessage = "Estimación creada en Zoho Books. Revisa el PDF y confirma el envío.";
                else ProposalCreateError = error;
                return RedirectToPage("./ProposalDetail", new { id });
            }
            ModelState.AddModelError(string.Empty, error ?? "No se pudo preparar la estimación.");
        }
        else ModelState.AddModelError(string.Empty, "Revisa el cliente, las cantidades, los precios y la vigencia.");

        if (await LoadAsync(ct) is { } redirect) return redirect;
        if (Draft.Lines.Count == 0) Draft.Lines.Add(new());
        return Page();
    }

    private async Task<IActionResult?> LoadAsync(CancellationToken ct)
    {
        ZohoConfigured = await zoho.IsConfiguredAsync(ct);
        if (!SurveyId.HasValue)
        {
            Intakes = await db.LevantamientoSurveys.AsNoTracking()
                .Where(x => (!ClientId.HasValue || x.ClientId == ClientId) && x.DecidedAt.HasValue && x.Client != null && x.Client.IsActive && !x.Client.IsTemporaryLead
                    && (x.Status == LevantamientoSurveyStatus.Feasible || x.Status == LevantamientoSurveyStatus.Quoted)
                    && x.ServiceOrderId == null && !db.SolutionProposals.Any(p => p.SurveyId == x.Id && p.VoidedAt == null))
                .OrderByDescending(x => x.DecidedAt).Take(150)
                .Select(x => new IntakeOption(x.Id, x.ExternalId, x.Client!.Name, x.Services)).ToListAsync(ct);
            return null;
        }

        Survey = await db.LevantamientoSurveys.AsNoTracking().Include(x => x.Client)
            .SingleOrDefaultAsync(x => x.Id == SurveyId.Value, ct);
        if (Survey == null) return NotFound();
        var existing = await db.SolutionProposals.AsNoTracking()
            .Where(x => x.SurveyId == SurveyId && x.VoidedAt == null)
            .Select(x => (Guid?)x.Id).SingleOrDefaultAsync(ct);
        if (existing.HasValue) return RedirectToPage("./ProposalDetail", new { id = existing });
        if (!SolutionProposalWorkflow.CanStart(Survey))
        {
            ProposalCreateError = "Selecciona una factibilidad viable de un cliente activo.";
            return RedirectToPage("./Proposals");
        }
        if (ZohoConfigured)
        {
            try { ZohoCustomers = await workflow.ListZohoCustomersAsync(Survey.Id, CustomerSearch, ct); }
            catch (InvalidOperationException ex) { ModelState.AddModelError(string.Empty, ex.Message); }
        }
        return null;
    }
}
