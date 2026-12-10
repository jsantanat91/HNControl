using System.ComponentModel.DataAnnotations;
using HNControl.Web.Models;
using HNControl.Web.Services.InternalDocuments;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HNControl.Web.Pages.InternalDocuments;

[Authorize(Policy = "EmployeeOnly")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class IndexModel(InternalDocumentAccess access, InternalDocumentWorkflow workflow, InternalDocumentStorage storage) : PageModel
{
    [BindProperty(SupportsGet = true)] public InternalDocumentLibrary? Library { get; set; }
    [BindProperty(SupportsGet = true)] public InternalDocumentKind? Kind { get; set; }
    [BindProperty(SupportsGet = true)] public InternalDocumentListMode Mode { get; set; } = InternalDocumentListMode.Published;
    [BindProperty(SupportsGet = true), StringLength(150)] public string? Search { get; set; }
    [BindProperty(SupportsGet = true), Range(1, int.MaxValue)] public int PageNumber { get; set; } = 1;
    public InternalDocumentList Result { get; private set; } = default!;
    public InternalDocumentLibrary[] Libraries { get; private set; } = [];
    public bool CanEdit { get; private set; }
    public bool CanReview { get; private set; }
    public bool StorageConfigured => storage.IsConfigured;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        var rights = await access.ForAsync(User, ct);
        Libraries = rights.Libraries;
        if (Libraries.Length == 0 || (Library.HasValue && !rights.CanView(Library.Value))) return Forbid();
        if (!ModelState.IsValid || !Enum.IsDefined(Mode) || (Kind.HasValue && !Enum.IsDefined(Kind.Value))) return BadRequest();
        CanEdit = Library.HasValue ? rights.CanEdit(Library.Value) : Libraries.Any(rights.CanEdit);
        CanReview = Libraries.Any(rights.CanReview);
        if (Mode == InternalDocumentListMode.Workflow && !CanReview) return Forbid();
        Result = await workflow.ListAsync(rights, Library, Mode, Search, Kind, PageNumber, ct);
        return Page();
    }
}
