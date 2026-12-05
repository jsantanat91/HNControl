using System.Security.Claims;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Pages.Projects;

[Authorize(Policy = "EmployeeOnly")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class HandoverModel(ApplicationDbContext db, IActionAccessService actions, ProjectHandoverService handovers,
    IConfiguration config, ILogger<HandoverModel> logger) : PageModel
{
    public Project Project { get; private set; } = default!;
    public bool IsAdmin => AppRoles.IsGlobalAdmin(User);
    [BindProperty(SupportsGet = true)] public string? Kind { get; set; }
    public string SelectedKind => Kind == ProjectHandoverService.Charter ? ProjectHandoverService.Charter : ProjectHandoverService.Handover;
    public ProjectHandoverService.ScopeCheck Scope { get; private set; } = new(null, null);
    public List<ProjectHandoverService.RevisionRow> Revisions { get; private set; } = [];
    [TempData] public string? Notice { get; set; }
    [TempData] public string? Error { get; set; }

    public async Task<IActionResult> OnGetAsync(Guid id, CancellationToken ct)
    {
        var denied = await LoadAsync(id, ct);
        if (denied != null) return denied;
        Revisions = await handovers.ListAsync(id, ct, SelectedKind);
        if (Project.Status == ProjectStatus.Open) Scope = await handovers.CurrentScopeAsync(Project, ct, SelectedKind);
        return Page();
    }

    public async Task<IActionResult> OnGetPdfAsync(Guid id, Guid revisionId, bool final, CancellationToken ct)
    {
        var denied = await LoadAsync(id, ct);
        if (denied != null) return denied;
        try
        {
            var pdf = await handovers.ReadPdfAsync(revisionId, id, final, ct);
            if (pdf == null) return NotFound();
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            return File(pdf.Bytes, "application/pdf", pdf.Name);
        }
        catch (InvalidOperationException ex) { return Fail(id, ex.Message); }
    }

    public async Task<IActionResult> OnPostIssueAsync(Guid id, string? expectedScopeSha256, bool confirm, CancellationToken ct)
    {
        if (!IsAdmin) return Forbid();
        if (!confirm) return Fail(id, "Confirma la emisión y el envío de las ligas a los firmantes.");
        Guid revisionId;
        try { revisionId = await handovers.IssueAsync(id, User.FindFirstValue(ClaimTypes.NameIdentifier), expectedScopeSha256, ct, SelectedKind); }
        catch (InvalidOperationException ex) { return Fail(id, ex.Message); }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "No se pudo emitir el acta del proyecto {ProjectId}", id);
            return Fail(id, "No se pudo emitir la revisión. Revisa si alguien más la emitió antes de reintentar.");
        }
        return await SendBatchAsync(id, revisionId, signed: false, ct, issued: true);
    }

    public async Task<IActionResult> OnPostSendPendingAsync(Guid id, Guid revisionId, CancellationToken ct)
    {
        if (!IsAdmin) return Forbid();
        return await SendBatchAsync(id, revisionId, signed: false, ct);
    }

    public async Task<IActionResult> OnPostResendAsync(Guid id, Guid revisionId, Guid signerId, CancellationToken ct)
    {
        if (!IsAdmin) return Forbid();
        try
        {
            await handovers.SendInvitationAsync(id, revisionId, signerId, resend: true, SignatureUrl, Actor(), ct);
            Notice = "Enviamos una liga nueva. La anterior ya no se puede usar.";
        }
        catch (InvalidOperationException ex) { Error = ex.Message; }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Reenvío de acta {HandoverId} no confirmado", revisionId);
            Error = "No se confirmó el nuevo envío. Revisa si el correo se recibió antes de reenviar la liga.";
        }
        return RedirectToPage(new { id, kind = SelectedKind });
    }

    public async Task<IActionResult> OnPostSendFinalAsync(Guid id, Guid revisionId, CancellationToken ct)
    {
        if (!IsAdmin) return Forbid();
        return await SendBatchAsync(id, revisionId, signed: true, ct);
    }

    private async Task<IActionResult> SendBatchAsync(Guid id, Guid revisionId, bool signed, CancellationToken ct, bool issued = false)
    {
        var revisions = await handovers.ListAsync(id, ct, SelectedKind);
        var row = revisions.SingleOrDefault(x => x.Id == revisionId);
        if (row == null) return NotFound();
        if (signed ? row.Completed == null : row.Completed != null || row.Superseded != null)
            return Fail(id, "La revisión ya no admite ese envío.");
        var recipients = row.Signers.Where(x => signed ? x.Confirmed == null : x.Signed == null && x.Attempted == null).ToList();
        foreach (var signer in recipients)
        {
            try
            {
                if (signed) await handovers.SendConfirmationAsync(id, revisionId, signer.Id, Actor(), ct);
                else await handovers.SendInvitationAsync(id, revisionId, signer.Id, resend: false, SignatureUrl, Actor(), ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                db.ChangeTracker.Clear();
                logger.LogWarning(ex, "Envio de acta {HandoverId} no confirmado para firmante {SignerId}", revisionId, signer.Id);
            }
        }
        var refreshed = (await handovers.ListAsync(id, ct, SelectedKind)).Single(x => x.Id == revisionId);
        var attemptedIds = recipients.Select(signer => signer.Id).ToHashSet();
        var sent = refreshed.Signers.Count(signer => attemptedIds.Contains(signer.Id) &&
            (signed ? signer.Confirmed.HasValue : signer.Notified.HasValue));
        Notice = (issued ? $"Acta revisión {row.Number:00} emitida. " : "")
            + (recipients.Count == 0 ? "Todos los correos aplicables ya están registrados." : $"{sent} de {recipients.Count} envíos confirmados en este intento.");
        if (sent < recipients.Count) Error = signed ? "Algunos envíos quedaron pendientes. Puedes volver a intentarlos desde el acta."
            : "Algunas invitaciones quedaron sin confirmación. Revisa cada destinatario y reenvía su liga si no la recibió.";
        return RedirectToPage(new { id, kind = SelectedKind });
    }

    private async Task<IActionResult?> LoadAsync(Guid id, CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking().Include(x => x.Client).SingleOrDefaultAsync(x => x.Id == id, ct);
        if (project == null) return NotFound();
        var canView = IsAdmin || await actions.HasActionAsync(User, AppActions.ProjectsEdit);
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!canView && (string.IsNullOrEmpty(userId) || userId != project.AssignedUserId)) return Forbid();
        Project = project;
        return null;
    }

    private string SignatureUrl(string token)
    {
        var configured = config["PublicLinks:BaseUrl"]?.Trim().TrimEnd('/');
        var url = string.IsNullOrWhiteSpace(configured)
            ? Url.Page("/Public/ProjectHandoverSign", pageHandler: null, values: new { token }, protocol: Request.Scheme)
            : $"{configured}/Public/ProjectHandoverSign/{token}";
        return Uri.TryCreate(url, UriKind.Absolute, out var result) && result.UserInfo.Length == 0
            && (result.Scheme == Uri.UriSchemeHttps || (result.Scheme == Uri.UriSchemeHttp && result.IsLoopback))
            ? result.AbsoluteUri : throw new InvalidOperationException("Configura una URL pública HTTPS para las firmas.");
    }

    private string Actor() => User.Identity?.Name ?? User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "Usuario interno";

    private IActionResult Fail(Guid id, string message) { Error = message; return RedirectToPage(new { id, kind = SelectedKind }); }
}
