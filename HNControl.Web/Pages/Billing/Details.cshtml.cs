using HNControl.Web.Models;
using HNControl.Web.Services;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HNControl.Web.Pages.Billing;

[Authorize(Policy = "EmployeeOnly")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class DetailsModel(IActionAccessService actions, ZohoBooksEstimates zoho, ZohoClientInvoiceLinks links, ZohoInvoiceDispatch dispatch) : PageModel
{
    public ZohoBooksEstimates.InvoiceDetail? Detail { get; private set; }
    [TempData] public string? DownloadError { get; set; }
    [TempData] public string? DispatchMessage { get; set; }
    [TempData] public string? InvoiceDraftMessage { get; set; }
    [TempData] public string? InvoiceDraftWarning { get; set; }
    [BindProperty] public bool Confirmed { get; set; }
    [BindProperty] public string? ConfirmationToken { get; set; }
    public string? Error { get; private set; }
    public string? EmailError { get; private set; }
    public bool CanManage { get; private set; }
    public bool EstimateTotalMismatch { get; private set; }
    public ZohoClientInvoiceLinks.ClientLink? ClientLink { get; private set; }
    public ZohoBooksEstimates.InvoiceEmailPreview? EmailPreview { get; private set; }
    public ZohoInvoiceAction? StampAttempt { get; private set; }
    public ZohoInvoiceAction? EmailAttempt { get; private set; }
    public bool CanStamp => CanManage && !EstimateTotalMismatch && StampAttempt is null
        && Detail is { } detail && ZohoInvoiceDispatch.CanStamp(detail);

    public async Task<IActionResult> OnGetAsync(string invoiceId, CancellationToken ct)
    {
        if (!await CanViewAsync()) return Forbid();
        if (!ZohoBooksCredentials.IsNumericId(invoiceId)) return NotFound();

        try
        {
            Detail = await zoho.GetInvoiceAsync(invoiceId, ct);
            var matched = await links.MatchAsync(User, [Detail.Invoice.CustomerId], ct);
            ClientLink = matched.GetValueOrDefault(Detail.Invoice.CustomerId);
            CanManage = await CanManageAsync();
            if (CanManage)
            {
                EstimateTotalMismatch = await dispatch.EstimateTotalMismatchAsync(Detail, ct);
                var submitted = await dispatch.ReadActionsAsync(Detail, ct);
                StampAttempt = submitted.SingleOrDefault(x => x.Action == ZohoInvoiceDispatch.Stamp);
                EmailAttempt = submitted.SingleOrDefault(x => x.Action == ZohoInvoiceDispatch.Email);
                if (!EstimateTotalMismatch && EmailAttempt is null && ZohoInvoiceDispatch.CanEmail(Detail))
                {
                    try { EmailPreview = await zoho.GetInvoiceEmailPreviewAsync(Detail, ct); }
                    catch (InvalidOperationException ex) { EmailError = ex.Message; }
                }
            }
        }
        catch (InvalidOperationException ex) { Error = ex.Message; }
        return Page();
    }

    public Task<IActionResult> OnPostStampAsync(string invoiceId, CancellationToken ct) => RunActionAsync(invoiceId, ZohoInvoiceDispatch.Stamp, ct);
    public Task<IActionResult> OnPostEmailAsync(string invoiceId, CancellationToken ct) => RunActionAsync(invoiceId, ZohoInvoiceDispatch.Email, ct);

    private async Task<IActionResult> RunActionAsync(string invoiceId, string action, CancellationToken ct)
    {
        if (!await CanViewAsync() || !await CanManageAsync()) return Forbid();
        if (!ZohoBooksCredentials.IsNumericId(invoiceId)) return NotFound();
        var actor = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(actor)) return Forbid();
        if (!Confirmed || ConfirmationToken is not { Length: 64 } token)
            DownloadError = "Confirma la operación antes de continuar.";
        else
        {
            try
            {
                await dispatch.RequestAsync(invoiceId, action, token, actor, ct);
                DispatchMessage = action == ZohoInvoiceDispatch.Stamp
                    ? "Zoho recibió la solicitud de timbrado. El UUID aparecerá cuando confirme el CFDI."
                    : "Zoho aceptó la solicitud de envío. Consulta el estado en esta misma factura.";
            }
            catch (InvalidOperationException ex) { DownloadError = ex.Message; }
        }
        return RedirectToPage("./Details", new { invoiceId });
    }

    public async Task<IActionResult> OnGetDownloadAsync(string invoiceId, string format, CancellationToken ct)
    {
        if (!await CanViewAsync()) return Forbid();
        if (!ZohoBooksCredentials.IsNumericId(invoiceId) || format is not ("pdf" or "xml")) return NotFound();

        try
        {
            var download = await zoho.DownloadInvoiceAsync(invoiceId, format == "xml", ct);
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            return File(download.Bytes, download.ContentType, download.FileName);
        }
        catch (InvalidOperationException ex)
        {
            DownloadError = ex.Message;
            return RedirectToPage("./Details", new { invoiceId });
        }
    }

    private async Task<bool> CanViewAsync() => AppRoles.IsGlobalAdmin(User) || await actions.HasActionAsync(User, AppActions.BillingViewAll);
    private async Task<bool> CanManageAsync() => AppRoles.IsGlobalAdmin(User) || await actions.HasActionAsync(User, AppActions.BillingManage);
}
