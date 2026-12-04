using System.Security.Claims;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Pages.Sales;

[Authorize(Policy = "EmployeeOnly")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class ProposalSigningModel(ApplicationDbContext db, IActionAccessService actions, ProposalSigningService signing,
    IConfiguration config, ILogger<ProposalSigningModel> logger) : PageModel
{
    public SolutionProposal Proposal { get; private set; } = default!;
    public ClientContactRoute? Route { get; private set; }
    public bool CanManage { get; private set; }
    public bool CanSignProvider => AppRoles.IsGlobalAdmin(User);
    public bool ContractSigned { get; private set; }
    [BindProperty] public ClientContactSelection Contacts { get; set; } = new();
    [TempData] public string? Notice { get; set; }
    [TempData] public string? Error { get; set; }

    public async Task<IActionResult> OnGetAsync(Guid id)
    {
        if (!await SolutionProposalWorkflow.CanViewAsync(User, actions)) return Forbid();
        var proposal = await db.SolutionProposals.AsNoTracking().Include(x => x.Client).SingleOrDefaultAsync(x => x.Id == id);
        if (proposal == null) return NotFound();
        Proposal = proposal;
        CanManage = await SolutionProposalWorkflow.CanManageAsync(User, actions);
        Route = ClientContactRouting.Read(proposal.NotificationContactsJson);
        Contacts = ClientContactRouting.Selection(proposal.NotificationContactsJson);
        ContractSigned = await ProposalSigningService.HasSignedContractAsync(db, proposal);
        return Page();
    }

    public async Task<IActionResult> OnGetDownloadPdfAsync(Guid id, bool original = false)
    {
        if (!await SolutionProposalWorkflow.CanViewAsync(User, actions)) return Forbid();
        var proposal = await db.SolutionProposals.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id);
        if (proposal == null) return NotFound();
        var signed = proposal.IsFullySigned && !original;
        try
        {
            var bytes = signed ? await signing.FinalPdfAsync(proposal) : ProposalSigningService.OriginalPdf(proposal);
            return File(bytes, "application/pdf", ProposalSigningService.FileName(proposal, signed));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "PDF de propuesta no disponible {ProposalId}", id);
            Error = "No se pudo abrir el PDF de la propuesta.";
            return RedirectToPage(new { id });
        }
    }

    public async Task<IActionResult> OnPostInviteAsync(Guid id, bool confirmRevision, string? expectedPdfSha256)
    {
        if (!await SolutionProposalWorkflow.CanManageAsync(User, actions)) return Forbid();
        if (!await ExistsAsync(id)) return NotFound();
        if (!ModelState.IsValid)
        {
            Error = "Revisa los contactos seleccionados.";
            return RedirectToPage(new { id });
        }
        try { await signing.PrepareInvitationAsync(id, Contacts, confirmRevision, expectedPdfSha256); }
        catch (Exception ex) { return Failure(id, ex, "No se pudo preparar la liga para firma."); }
        try
        {
            await signing.SendInvitationAsync(id, PublicSignatureUrl);
            Notice = "Enviamos la liga de firma al contacto designado.";
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Invitación de propuesta pendiente de enviar {ProposalId}", id);
            Error = "La revisión quedó guardada. No se confirmó el envío por correo. Puedes reintentar desde esta pantalla.";
        }
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostSignProviderAsync(Guid id, string? sigDataUrl, bool acceptTerms)
    {
        if (!CanSignProvider) return Forbid();
        if (!await ExistsAsync(id)) return NotFound();
        try { await signing.SignProviderAsync(id, User.FindFirstValue(ClaimTypes.NameIdentifier), sigDataUrl, acceptTerms); }
        catch (Exception ex) { return Failure(id, ex, "No se pudo guardar la firma de HN y su PDF. Puedes reintentar."); }
        return await ConfirmAsync(id);
    }

    public async Task<IActionResult> OnPostConfirmAsync(Guid id)
    {
        if (!await SolutionProposalWorkflow.CanManageAsync(User, actions)) return Forbid();
        if (!await ExistsAsync(id)) return NotFound();
        return await ConfirmAsync(id);
    }

    private async Task<IActionResult> ConfirmAsync(Guid id)
    {
        try
        {
            await signing.SendConfirmationAsync(id);
            Notice = "La propuesta tiene ambas firmas y la confirmación por correo quedó registrada. Ya puedes preparar el contrato.";
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Confirmación pendiente para propuesta {ProposalId}", id);
            Error = "No se confirmó el envío por correo. Si ya están ambas firmas, puedes continuar al contrato y reintentar el envío después.";
        }
        return RedirectToPage(new { id });
    }

    private Task<bool> ExistsAsync(Guid id) => db.SolutionProposals.AnyAsync(x => x.Id == id);

    private string PublicSignatureUrl(string token)
    {
        var baseUrl = config["PublicLinks:BaseUrl"]?.TrimEnd('/');
        var url = string.IsNullOrWhiteSpace(baseUrl)
            ? Url.Page("/Public/SolutionProposal", pageHandler: null, values: new { token }, protocol: Request.Scheme)
            : $"{baseUrl}/Public/SolutionProposal/{token}";
        return Uri.TryCreate(url, UriKind.Absolute, out var absolute) && (absolute.Scheme == "https" || absolute.Scheme == "http")
            ? absolute.AbsoluteUri : throw new InvalidOperationException("La URL pública para firmas no está configurada.");
    }

    private IActionResult Failure(Guid id, Exception ex, string fallback)
    {
        logger.LogWarning(ex, "No se pudo actualizar la firma de propuesta {ProposalId}", id);
        Error = ex switch
        {
            DbUpdateConcurrencyException => "Otra persona actualizó la propuesta. Revisa su estado y vuelve a intentarlo.",
            ArgumentException or InvalidOperationException => ex.Message,
            _ => fallback
        };
        return RedirectToPage(new { id });
    }
}
