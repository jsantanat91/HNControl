using System.Security.Claims;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Pages.Billing;

[Authorize(Policy = "EmployeeOnly")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class CreateModel(ApplicationDbContext db, IActionAccessService actions, ZohoInvoiceDraftWorkflow workflow,
    ZohoBooksEstimates zoho) : PageModel
{
    public sealed record ClientOption(Guid Id, string Name, string Code, string? Rfc);

    [BindProperty(SupportsGet = true)] public Guid? ClientId { get; set; }
    [BindProperty(SupportsGet = true)] public Guid? ProposalId { get; set; }
    [BindProperty(SupportsGet = true)] public string? EstimateId { get; set; }
    [BindProperty(SupportsGet = true)] public string? ClientSearch { get; set; }
    [BindProperty(SupportsGet = true)] public string? CustomerSearch { get; set; }
    [BindProperty] public Guid OperationId { get; set; }
    [BindProperty] public InvoiceCreationRequest Draft { get; set; } = new();
    [TempData] public string? InvoiceDraftMessage { get; set; }
    [TempData] public string? InvoiceDraftWarning { get; set; }

    public Client? Client { get; private set; }
    public bool Configured { get; private set; }
    public bool Ready { get; private set; }
    public bool IsViewingAttempt { get; private set; }
    public bool HasEstimate => EstimateId != null;
    public string? EstimateNumber { get; private set; }
    public string? EstimateAmount { get; private set; }
    public IReadOnlyList<ZohoInvoiceDraftOperation> History { get; private set; } = [];
    public IReadOnlyList<ClientOption> ClientOptions { get; private set; } = [];
    public IReadOnlyList<ZohoEstimateCustomer> CustomerOptions { get; private set; } = [];
    public IReadOnlyList<ZohoInvoiceTax> Taxes { get; private set; } = [];
    public IReadOnlyList<ZohoInvoiceCatalogItem> Catalog { get; private set; } = [];
    public IReadOnlyDictionary<string, (string ZohoKey, string Label)> CfdiUses => ZohoBooksEstimates.InvoiceCfdiUses;

    public async Task<IActionResult> OnGetAsync(Guid? operationId, CancellationToken ct)
    {
        if (!await ZohoInvoiceDraftWorkflow.CanManageAsync(User, actions)) return Forbid();
        if (operationId.HasValue)
        {
            var operation = await workflow.GetOperationAsync(operationId.Value, ct);
            if (operation == null) return NotFound();
            if (operation.InvoiceId is { } id) return RedirectToPage("./Details", new { invoiceId = id });
            IsViewingAttempt = true;
            ProposalId = null;
            EstimateId = null;
            ClientId = operation.ClientId;
        }
        if (await LoadClientAsync(ct) is { } problem) return problem;
        OperationId = Guid.NewGuid();
        Draft.IssueDate = DateOnly.FromDateTime(AppTime.Today);
        Draft.CfdiUseCode = Client?.CfdiUseCodeDefault ?? "";
        Draft.Lines.Add(new());
        if (await LoadFormAsync(true, ct) is { } redirect) return redirect;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!await ZohoInvoiceDraftWorkflow.CanManageAsync(User, actions)) return Forbid();
        if (await LoadClientAsync(ct) is { } problem) return problem;
        if (Client == null) return BadRequest();
        if (ModelState.IsValid)
        {
            try
            {
                var operation = await workflow.CreateAsync(OperationId, Client, proposal, EstimateId, Draft,
                    User.FindFirstValue(ClaimTypes.NameIdentifier), ct);
                if (operation.ClientId != Client.Id) return BadRequest();
                if (operation.InvoiceId is { } invoiceId)
                {
                    InvoiceDraftMessage = $"Borrador {operation.InvoiceNumber} guardado en Zoho Books.";
                    InvoiceDraftWarning = operation.Error;
                    return RedirectToPage("./Details", new { invoiceId });
                }
                if (operation.Status == ZohoInvoiceDraftOperation.Submitted)
                {
                    InvoiceDraftWarning = operation.Error ?? "La solicitud está pendiente de confirmación. Consulta Zoho Books desde el historial.";
                    return RedirectToPage(new { clientId = Client.Id, operationId = operation.Id });
                }
                ModelState.AddModelError(string.Empty, operation.Error ?? "Zoho Books rechazó la solicitud.");
                ModelState.Remove(nameof(OperationId));
                OperationId = Guid.NewGuid();
            }
            catch (InvalidOperationException ex) { ModelState.AddModelError(string.Empty, ex.Message); }
        }
        if (Draft.Lines.Count == 0) Draft.Lines.Add(new());
        if (await LoadFormAsync(false, ct) is { } redirect) return redirect;
        return Page();
    }

    public async Task<IActionResult> OnPostReconcileAsync(Guid operationId, CancellationToken ct)
    {
        if (!await ZohoInvoiceDraftWorkflow.CanManageAsync(User, actions)) return Forbid();
        var operation = await workflow.GetOperationAsync(operationId, ct);
        if (operation == null) return NotFound();
        try
        {
            operation = await workflow.ReconcileAsync(operationId, ct) ?? operation;
            if (operation.InvoiceId is { } id)
            {
                InvoiceDraftWarning = operation.Error;
                return RedirectToPage("./Details", new { invoiceId = id });
            }
            InvoiceDraftWarning = "Aún no se localiza la factura en Zoho Books. Conserva esta referencia para continuar la consulta.";
        }
        catch (InvalidOperationException ex) { InvoiceDraftWarning = ex.Message; }
        return RedirectToPage(new { clientId = operation.ClientId, operationId });
    }

    private SolutionProposal? proposal;

    private async Task<IActionResult?> LoadClientAsync(CancellationToken ct)
    {
        if (ProposalId.HasValue)
        {
            proposal = await db.SolutionProposals.AsNoTracking().SingleOrDefaultAsync(x => x.Id == ProposalId, ct);
            if (proposal is not { HasZohoEstimate: true, VoidedAt: null } || (ClientId.HasValue && proposal.ClientId != ClientId)
                || (EstimateId != null && EstimateId != proposal.ZohoEstimateId)) return NotFound();
            ClientId = proposal.ClientId;
            EstimateId = proposal.ZohoEstimateId;
        }
        if (EstimateId != null && (!ClientId.HasValue || !ZohoBooksCredentials.IsNumericId(EstimateId))) return BadRequest();
        if (ClientId.HasValue)
        {
            Client = await db.Clients.AsNoTracking().SingleOrDefaultAsync(x => x.Id == ClientId && x.IsActive && !x.IsTemporaryLead, ct);
            if (Client == null) return NotFound();
            History = await workflow.GetHistoryAsync(Client.Id, ct);
        }
        else
        {
            var term = LevantamientoSurveyService.Clip(ClientSearch, 100).ToUpperInvariant();
            var clients = db.Clients.AsNoTracking().Where(x => x.IsActive && !x.IsTemporaryLead);
            if (term.Length > 0)
                clients = clients.Where(x => x.Name.ToUpper().Contains(term) || x.ClientCode.ToUpper().Contains(term)
                    || (x.Rfc != null && x.Rfc.ToUpper().Contains(term)));
            ClientOptions = await clients.OrderBy(x => x.Name).Take(200).Select(x => new ClientOption(x.Id, x.Name, x.ClientCode, x.Rfc)).ToListAsync(ct);
        }
        Configured = await zoho.IsConfiguredAsync(ct);
        return null;
    }

    private async Task<IActionResult?> LoadFormAsync(bool setup, CancellationToken ct)
    {
        if (Client == null || !Configured || IsViewingAttempt) return null;
        try
        {
            if (EstimateId != null)
            {
                var connection = await zoho.GetInvoiceConnectionAsync(ct);
                if (await workflow.FindEstimateOperationAsync(EstimateId, connection, ct) is { } op && op.ClientId == Client.Id)
                    return op.InvoiceId is { } invoiceId ? RedirectToPage("./Details", new { invoiceId }) : RedirectToPage(new { operationId = op.Id });
                var source = await workflow.ReadSourceAsync(Client, proposal, EstimateId, ct);
                EstimateNumber = source.Number;
                EstimateAmount = $"{source.Total:N2} {source.Currency}";
                CustomerOptions = [source.Account.Customer];
                if (setup)
                {
                    Draft.Lines = source.Lines;
                    Draft.IncludesTax = source.IncludesTax;
                }
            }
            else CustomerOptions = await workflow.SearchCustomersAsync(Client, CustomerSearch, ct);
            if (CustomerOptions.Count == 0) return null;
            if (setup && CustomerOptions.Count == 1) Draft.CustomerId = CustomerOptions[0].Id;
            Taxes = await workflow.GetTaxesAsync(ct);
            if (!HasEstimate)
            {
                var connection = await zoho.GetInvoiceConnectionAsync(ct);
                Catalog = await zoho.GetInvoiceCatalogAsync(connection, ct);
            }
            Ready = true;
        }
        catch (InvalidOperationException ex) { ModelState.AddModelError(string.Empty, ex.Message); }
        return null;
    }
}
