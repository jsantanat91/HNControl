using HNControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HNControl.Web.Pages.Public;

[AllowAnonymous]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(1_500_000)]
[RequestFormLimits(ValueLengthLimit = 1_500_000)]
public sealed class ProjectHandoverSignModel(ProjectHandoverService handovers, ILogger<ProjectHandoverSignModel> logger) : PageModel
{
    public ProjectHandoverService.PublicSignature Act { get; private set; } = default!;
    public string? Error { get; private set; }

    public async Task<IActionResult> OnGetAsync(string token, CancellationToken ct) => await LoadAsync(token, ct) ? Page() : NotFound();

    public async Task<IActionResult> OnGetPdfAsync(string token, bool final, CancellationToken ct)
    {
        if (!await LoadAsync(token, ct) || (final && !Act.IsComplete)) return NotFound();
        try
        {
            var pdf = await handovers.ReadPdfAsync(Act.Id, null, final, ct);
            return pdf == null ? NotFound() : File(pdf.Bytes, "application/pdf", pdf.Name);
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "No se pudo comprobar el PDF del acta {HandoverId}", Act.Id);
            return StatusCode(503, "No se pudo comprobar el documento. Solicita ayuda a HN Solutions.");
        }
    }

    public async Task<IActionResult> OnPostSignAsync(string token, string? sigDataUrl, bool acceptTerms, CancellationToken ct)
    {
        if (!await LoadAsync(token, ct)) return NotFound();
        if (Act.Signed.HasValue) return RedirectToPage(new { token });
        try { await handovers.SignAsync(token, sigDataUrl, acceptTerms, ct); }
        catch (InvalidOperationException ex) { Error = ex.Message; return Page(); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "No se pudo registrar una firma de acta {HandoverId}", Act.Id);
            Error = "No se pudo registrar tu firma. Vuelve a intentarlo.";
            return Page();
        }
        return RedirectToPage(new { token });
    }

    private async Task<bool> LoadAsync(string token, CancellationToken ct)
    {
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        var record = await handovers.ReadPublicAsync(token, ct);
        if (record == null) return false;
        Act = record;
        return true;
    }
}
