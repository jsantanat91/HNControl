using HNControl.Web.Data;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Proposal = HNControl.Web.Models.SolutionProposal;

namespace HNControl.Web.Pages.Public;

[AllowAnonymous]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class SolutionProposalModel(ApplicationDbContext db, ProposalSigningService signing,
    ILogger<SolutionProposalModel> logger) : PageModel
{
    public Proposal Proposal { get; private set; } = default!;
    public RoutedContact Signer { get; private set; } = default!;
    public string? Error { get; private set; }

    public async Task<IActionResult> OnGetAsync(string token) => await LoadAsync(token) ? Page() : NotFound();

    public async Task<IActionResult> OnGetDownloadPdfAsync(string token, bool original = false)
    {
        if (!await LoadAsync(token)) return NotFound();
        var signed = Proposal.IsFullySigned && !original;
        try
        {
            var bytes = signed ? await signing.FinalPdfAsync(Proposal) : ProposalSigningService.OriginalPdf(Proposal);
            return File(bytes, "application/pdf", ProposalSigningService.FileName(Proposal, signed));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "PDF de propuesta no disponible {ProposalId}", Proposal.Id);
            return StatusCode(503, "No se pudo abrir el documento. Solicita a HN Solutions que revise la propuesta.");
        }
    }

    public async Task<IActionResult> OnPostSignAsync(string token, string? sigDataUrl, bool acceptTerms)
    {
        if (!await LoadAsync(token)) return NotFound();
        try { await signing.SignClientAsync(Proposal.Id, token, sigDataUrl, acceptTerms); }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            if (!await LoadAsync(token)) return NotFound();
            if (Proposal.ClientSignedAt.HasValue) return RedirectToPage(new { token });
            Error = "La propuesta se actualizó. Vuelve a revisar el documento y a firmar.";
            return Page();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "No se pudo firmar la propuesta {ProposalId}", Proposal.Id);
            Error = ex is InvalidOperationException ? ex.Message : "No se pudo registrar la firma. Vuelve a intentarlo.";
            return Page();
        }
        return RedirectToPage(new { token });
    }

    private async Task<bool> LoadAsync(string token)
    {
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (token?.Length != 64 || !token.All(Uri.IsHexDigit)) return false;
        var proposal = await db.SolutionProposals.AsNoTracking().Include(p => p.Client)
            .SingleOrDefaultAsync(p => p.SigningToken == token);
        if (proposal == null || !ProposalSigningService.CanRead(proposal, DateTime.UtcNow)
            || ClientContactRouting.Read(proposal.NotificationContactsJson) is not { } route || route.ClientId != proposal.ClientId)
            return false;
        Proposal = proposal;
        Signer = route.Primary;
        return true;
    }
}
