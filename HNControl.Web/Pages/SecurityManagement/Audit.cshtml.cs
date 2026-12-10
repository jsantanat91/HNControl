using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using HNControl.Web.Services.SecurityManagement;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Pages.SecurityManagement;

[Authorize(Policy = "EmployeeOnly")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AuditModel(ApplicationDbContext db, IActionAccessService actions) : PageModel
{
    private const int PageSize = 30;
    public IReadOnlyDictionary<string, string> Types => SgsiAuditWriter.Labels;
    public IReadOnlyList<SgsiAuditEvent> Events { get; private set; } = [];
    public IReadOnlyDictionary<string, string> Actors { get; private set; } = new Dictionary<string, string>();
    public int PageNumber { get; private set; }
    public bool HasMore { get; private set; }
    public string? Kind { get; private set; }
    public bool FailedOnly { get; private set; }

    public async Task<IActionResult> OnGetAsync(string? kind, bool failedOnly, int pageNumber = 1, CancellationToken ct = default)
    {
        if (!await actions.HasActionAsync(User, AppActions.SecurityManagementView)
            || !await actions.HasActionAsync(User, AppActions.SecurityManagementAudit))
            return Forbid();
        if (!string.IsNullOrWhiteSpace(kind) && !Types.ContainsKey(kind)) return BadRequest();

        Kind = kind;
        FailedOnly = failedOnly;
        PageNumber = Math.Clamp(pageNumber, 1, 10000);
        var query = db.Set<SgsiAuditEvent>().AsNoTracking();
        if (!string.IsNullOrWhiteSpace(kind)) query = query.Where(x => x.Action == kind);
        if (failedOnly) query = query.Where(x => !x.Succeeded);
        var rows = await query.OrderByDescending(x => x.At).ThenByDescending(x => x.Id).Skip((PageNumber - 1) * PageSize)
            .Take(PageSize + 1).ToListAsync(ct);
        Events = rows.Take(PageSize).ToList();
        HasMore = rows.Count > PageSize;
        var ids = Events.Select(x => x.ActorId).Where(x => x.Length > 0).Distinct().ToList();
        Actors = await db.EmployeeProfiles.AsNoTracking().Where(x => ids.Contains(x.UserId))
            .ToDictionaryAsync(x => x.UserId, x => x.FullName, ct);
        return Page();
    }
}
