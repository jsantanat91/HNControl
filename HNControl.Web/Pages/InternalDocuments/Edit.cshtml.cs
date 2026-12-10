using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services.InternalDocuments;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Pages.InternalDocuments;

[Authorize(Policy = "EmployeeOnly")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(InternalDocumentStorage.MaxBytes + 64 * 1024)]
[RequestFormLimits(MultipartBodyLengthLimit = InternalDocumentStorage.MaxBytes + 64 * 1024)]
public sealed class EditModel(ApplicationDbContext db, InternalDocumentAccess access, InternalDocumentWorkflow workflow,
    InternalDocumentStorage storage) : PageModel
{
    [BindProperty] public InternalDocumentInput Input { get; set; } = new();
    [BindProperty] public IFormFile? FileUpload { get; set; }
    [TempData] public string? Notice { get; set; }
    public bool StorageConfigured => storage.IsConfigured;
    public InternalDocumentLibrary[] Libraries { get; private set; } = [];
    public InternalDocumentDetail? Existing { get; private set; }
    public List<OwnerOption> Owners { get; private set; } = [];
    public sealed record OwnerOption(string Id, string Name, string Position);

    public async Task<IActionResult> OnGetAsync(Guid? id, InternalDocumentLibrary? library, CancellationToken ct)
    {
        var blocked = await LoadAsync(id, ct);
        if (blocked is not null) return blocked;
        if (Existing is { Latest: { } latest } existing)
        {
            Input = new()
            {
                Library = existing.Document.Library, Kind = latest.Kind, Title = latest.Title, Tags = latest.Tags,
                OwnerUserId = latest.OwnerUserId, WorkflowVersion = existing.Document.WorkflowVersion
            };
        }
        else
        {
            if (library.HasValue && !Libraries.Contains(library.Value)) return Forbid();
            Input.Library = library ?? Libraries[0];
        }
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(Guid? id, CancellationToken ct)
    {
        var blocked = await LoadAsync(id, ct);
        if (blocked is not null) return blocked;
        if (!ModelState.IsValid) return Page();
        try
        {
            var saved = await workflow.SaveAsync(User, id, Input, FileUpload, ct);
            Notice = "Borrador guardado.";
            return RedirectToPage("./Details", new { id = saved.DocumentId, revisionId = saved.RevisionId });
        }
        catch (UnauthorizedAccessException) { return Forbid(); }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (InternalDocumentException ex)
        {
            ModelState.AddModelError("", ex.Message);
            return Page();
        }
    }

    private async Task<IActionResult?> LoadAsync(Guid? id, CancellationToken ct)
    {
        var rights = await access.ForAsync(User, ct);
        Libraries = rights.Libraries.Where(rights.CanEdit).ToArray();
        if (Libraries.Length == 0) return Forbid();
        if (id.HasValue)
        {
            Existing = await workflow.DetailAsync(User, id.Value, null, ct);
            if (Existing is null) return NotFound();
            if (!Existing.CanEdit) return Forbid();
            if (Existing.Document.ArchivedAt.HasValue || Existing.Latest?.State == InternalDocumentState.InReview)
                return RedirectToPage("./Details", new { id = id.Value, revisionId = Existing.Latest?.Id });
        }
        Owners = await db.EmployeeProfiles.AsNoTracking().Where(x => x.IsActive)
            .OrderBy(x => x.FullName).ThenBy(x => x.UserId)
            .Select(x => new OwnerOption(x.UserId, x.FullName, x.Position ?? "")).ToListAsync(ct);
        return null;
    }
}
