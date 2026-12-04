using System.ComponentModel.DataAnnotations;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HNControl.Web.Pages.Billing;

[Authorize(Policy = "EmployeeOnly")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class IndexModel(IActionAccessService actions, ZohoBooksEstimates zoho) : PageModel
{
    [BindProperty(SupportsGet = true), StringLength(100)] public string? Search { get; set; }
    [BindProperty(SupportsGet = true)] public string? Status { get; set; }
    [BindProperty(SupportsGet = true), DataType(DataType.Date)] public DateOnly? From { get; set; }
    [BindProperty(SupportsGet = true), DataType(DataType.Date)] public DateOnly? Until { get; set; }
    [BindProperty(SupportsGet = true), Range(1, 2000)] public int PageNumber { get; set; } = 1;
    public ZohoBooksEstimates.InvoicePage? Invoices { get; private set; }
    public bool Configured { get; private set; }
    public bool CanConfigure => AppRoles.IsGlobalAdmin(User);
    public string? Error { get; private set; }

    public static IReadOnlyList<string> StatusOptions { get; } = ["draft", "sent", "viewed", "unpaid", "overdue", "partially_paid", "paid", "void"];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!CanConfigure && !await actions.HasActionAsync(User, AppActions.BillingViewAll)) return Forbid();
        Configured = await zoho.IsConfiguredAsync(ct);
        if (!Configured) return Page();
        if (!ModelState.IsValid || From > Until || !ZohoBooksEstimates.IsInvoiceStatusFilter(Status))
        {
            Error = "Revisa el texto, el estado y el intervalo de fechas.";
            return Page();
        }
        try { Invoices = await zoho.ListInvoicesAsync(Search, Status, From, Until, PageNumber, ct); }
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
