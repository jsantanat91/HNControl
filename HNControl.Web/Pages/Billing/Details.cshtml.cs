using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HNControl.Web.Pages.Billing;

[Authorize(Policy = "EmployeeOnly")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class DetailsModel(IActionAccessService actions, ZohoBooksEstimates zoho) : PageModel
{
    public ZohoBooksEstimates.InvoiceDetail? Detail { get; private set; }
    [TempData] public string? DownloadError { get; set; }
    public string? Error { get; private set; }

    public async Task<IActionResult> OnGetAsync(string invoiceId, CancellationToken ct)
    {
        if (!await CanViewAsync()) return Forbid();
        if (!ZohoBooksCredentials.IsNumericId(invoiceId)) return NotFound();

        try { Detail = await zoho.GetInvoiceAsync(invoiceId, ct); }
        catch (InvalidOperationException ex) { Error = ex.Message; }
        return Page();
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
}
