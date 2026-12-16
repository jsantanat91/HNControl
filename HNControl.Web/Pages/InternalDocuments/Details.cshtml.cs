using HNControl.Web.Models;
using HNControl.Web.Services.InternalDocuments;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HNControl.Web.Pages.InternalDocuments;

[Authorize(Policy = "EmployeeOnly")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class DetailsModel(InternalDocumentWorkflow workflow) : PageModel
{
    public InternalDocumentDetail Detail { get; private set; } = default!;
    [TempData] public string? Notice { get; set; }
    [TempData] public string? Error { get; set; }

    public async Task<IActionResult> OnGetAsync(Guid id, Guid? revisionId, CancellationToken ct)
    {
        var detail = await workflow.DetailAsync(User, id, revisionId, ct);
        if (detail is null) return NotFound();
        Detail = detail;
        return Page();
    }

    public async Task<IActionResult> OnGetDownloadAsync(Guid id, Guid revisionId, CancellationToken ct)
    {
        try
        {
            var (file, name) = await workflow.DownloadAsync(User, id, revisionId, ct);
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            return File(file, "application/octet-stream", name);
        }
        catch (UnauthorizedAccessException) { return NotFound(); }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (InternalDocumentException ex)
        {
            Error = ex.Message;
            return RedirectToPage(new { id, revisionId });
        }
    }

    public Task<IActionResult> OnPostSubmitAsync(Guid id, Guid revisionId, int version, CancellationToken ct) =>
        MoveAsync(id, revisionId, version, InternalDocumentEventKind.Submitted, null, ct);

    public Task<IActionResult> OnPostReturnAsync(Guid id, Guid revisionId, int version, string? reason, CancellationToken ct) =>
        MoveAsync(id, revisionId, version, InternalDocumentEventKind.Returned, reason, ct);

    public Task<IActionResult> OnPostPublishAsync(Guid id, Guid revisionId, int version, string? reason, CancellationToken ct) =>
        MoveAsync(id, revisionId, version, InternalDocumentEventKind.Published, reason, ct);

    public Task<IActionResult> OnPostArchiveAsync(Guid id, Guid revisionId, int version, string? reason, CancellationToken ct) =>
        MoveAsync(id, revisionId, version, InternalDocumentEventKind.Archived, reason, ct);

    public Task<IActionResult> OnPostRestoreAsync(Guid id, Guid revisionId, int version, string? reason, CancellationToken ct) =>
        MoveAsync(id, revisionId, version, InternalDocumentEventKind.Restored, reason, ct);

    private async Task<IActionResult> MoveAsync(Guid id, Guid revisionId, int version, InternalDocumentEventKind action,
        string? reason, CancellationToken ct)
    {
        if (!ModelState.IsValid || revisionId == Guid.Empty || version < 1) return BadRequest();
        try
        {
            await workflow.TransitionAsync(User, id, revisionId, version, action, reason, ct);
            Notice = action.Name();
        }
        catch (UnauthorizedAccessException) { return Forbid(); }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (InternalDocumentException ex) { Error = ex.Message; }
        return RedirectToPage(new { id, revisionId });
    }
}
