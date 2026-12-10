using HNControl.Web.Data;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Pages.Clients;

[Authorize(Policy = "EmployeeOnly")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SyncZohoModel(ApplicationDbContext db, ZohoClientContactSync sync) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? ReturnTo { get; set; }
    [BindProperty(SupportsGet = true)] public Guid? SurveyId { get; set; }
    public Guid ClientId { get; private set; }
    public ZohoClientContactSync.Review? Review { get; private set; }
    public string? Error { get; private set; }

    public async Task<IActionResult> OnGetAsync(Guid id, CancellationToken ct) => await ReadAsync(id, ct);

    public async Task<IActionResult> OnPostAsync(Guid id, string? signature, bool confirmed, CancellationToken ct)
    {
        ClientId = id;
        try
        {
            var result = await sync.ApplyAsync(User, id, signature, confirmed && ModelState.IsValid, ct);
            if (await CanReturnToProposalAsync(id, ct))
            {
                TempData["ProposalCreateMessage"] = result;
                return RedirectToPage("/Sales/ProposalCreate", new { clientId = id, surveyId = SurveyId });
            }
            TempData["ClientDetailsInfo"] = result;
            TempData["ClientDetailsInfoType"] = "success";
            return RedirectToPage("./Details", null, new { id }, "client-data");
        }
        catch (UnauthorizedAccessException) { return Forbid(); }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (InvalidOperationException ex)
        {
            Error = ex.Message;
            return Page();
        }
    }

    private async Task<IActionResult> ReadAsync(Guid id, CancellationToken ct)
    {
        ClientId = id;
        try { Review = await sync.PrepareAsync(User, id, ct); }
        catch (UnauthorizedAccessException) { return Forbid(); }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (InvalidOperationException ex) { Error = ex.Message; }
        return Page();
    }

    private async Task<bool> CanReturnToProposalAsync(Guid clientId, CancellationToken ct)
    {
        if (ReturnTo != "proposal") return false;
        if (!SurveyId.HasValue) return true;
        var survey = await db.LevantamientoSurveys.AsNoTracking().Include(x => x.Client)
            .SingleOrDefaultAsync(x => x.Id == SurveyId && x.ClientId == clientId, ct);
        return survey != null && SolutionProposalWorkflow.CanStart(survey);
    }
}
