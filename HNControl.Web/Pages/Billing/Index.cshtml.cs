using System.ComponentModel.DataAnnotations;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HNControl.Web.Pages.Billing;

[Authorize(Policy = "EmployeeOnly")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class IndexModel(IActionAccessService actions, ZohoBooksEstimates zoho, ZohoClientInvoiceLinks links) : PageModel
{
    [BindProperty(SupportsGet = true), StringLength(100)] public string? Search { get; set; }
    [BindProperty(SupportsGet = true)] public string? Status { get; set; }
    [BindProperty(SupportsGet = true), DataType(DataType.Date)] public DateOnly? From { get; set; }
    [BindProperty(SupportsGet = true), DataType(DataType.Date)] public DateOnly? Until { get; set; }
    [BindProperty(SupportsGet = true), Range(1, 2000)] public int PageNumber { get; set; } = 1;
    [BindProperty(SupportsGet = true)] public Guid? ClientId { get; set; }
    [BindProperty(SupportsGet = true), StringLength(32)] public string? AccountId { get; set; }
    public ZohoBooksEstimates.InvoicePage? Invoices { get; private set; }
    public ZohoClientInvoiceLinks.ClientAccounts? ClientAccounts { get; private set; }
    public IReadOnlyDictionary<string, ZohoClientInvoiceLinks.ClientLink> ClientLinks { get; private set; } =
        new Dictionary<string, ZohoClientInvoiceLinks.ClientLink>();
    public bool Configured { get; private set; }
    public bool CanConfigure => AppRoles.IsGlobalAdmin(User);
    public bool CanManage { get; private set; }
    public string? Error { get; private set; }

    public static IReadOnlyList<string> StatusOptions { get; } = ["draft", "sent", "viewed", "unpaid", "overdue", "partially_paid", "paid", "void"];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!CanConfigure && !await actions.HasActionAsync(User, AppActions.BillingViewAll)) return Forbid();
        CanManage = CanConfigure || await actions.HasActionAsync(User, AppActions.BillingManage);
        Configured = await zoho.IsConfiguredAsync(ct);
        if (!Configured) return Page();
        if (!ModelState.IsValid || From > Until || !ZohoBooksEstimates.IsInvoiceStatusFilter(Status))
        {
            Error = "Revisa el texto, el estado y el intervalo de fechas.";
            return Page();
        }
        try
        {
            if (ClientId is { } clientId)
            {
                ClientAccounts = await links.FindAccountsAsync(User, clientId, AccountId, ct);
                if (ClientAccounts is null) return NotFound();
                if (ClientAccounts.Accounts.Count != 1)
                {
                    if (ClientAccounts.Accounts.Count == 0) Error = "No encontramos una cuenta de Zoho que coincida con este cliente.";
                    return Page();
                }
                AccountId = ClientAccounts.Accounts[0].Id;
            }
            else AccountId = null;

            Invoices = await zoho.ListInvoicesAsync(Search, Status, From, Until, PageNumber, ct, AccountId);
            ClientLinks = ClientAccounts is not null && AccountId is not null
                ? new Dictionary<string, ZohoClientInvoiceLinks.ClientLink> { [AccountId] = ClientAccounts.Client }
                : await links.MatchAsync(User, Invoices.Rows.Select(x => x.CustomerId), ct);
        }
        catch (InvalidOperationException ex) { Error = ex.Message; }
        return Page();
    }

    public static string StatusLabel(string? status) => status switch
    {
        "draft" => "Borrador",
        "sent" => "Enviada",
        "viewed" => "Vista",
        "unpaid" => "Pendiente",
        "overdue" => "Vencida",
        "partially_paid" => "Pago parcial",
        "paid" => "Pagada",
        "void" or "cancelled" or "canceled" => "Anulada",
        "pending_approval" => "Por aprobar",
        "approved" => "Aprobada",
        _ => "Sin clasificar"
    };

    public static string StatusClass(string? status) => status switch
    {
        "paid" => "zb-pill-ok",
        "partially_paid" or "unpaid" or "pending_approval" => "zb-pill-wait",
        "overdue" or "void" or "cancelled" or "canceled" => "zb-pill-issue",
        _ => ""
    };

    public static string Date(DateOnly? value) => value?.ToString("dd/MM/yyyy") ?? "—";
    public static string Money(decimal? value, string currency) => value is { } amount
        ? amount.ToString("N2") + (string.IsNullOrWhiteSpace(currency) ? "" : " " + currency) : "—";
}
