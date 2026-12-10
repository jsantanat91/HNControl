using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Pages.EmployeeRecords;

[Authorize(Policy = "EmployeeOnly")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class IndexModel(ApplicationDbContext db, IActionAccessService actions) : PageModel
{
    private const int PageSize = 24;
    public sealed record Person(string Id, string Name, string Number, string Position, bool IsActive);
    public IReadOnlyList<Person> People { get; private set; } = [];
    public string Search { get; private set; } = "";
    public string State { get; private set; } = "active";
    public int PageNumber { get; private set; }
    public bool HasMore { get; private set; }

    public async Task<IActionResult> OnGetAsync(string? search, string? state, int pageNumber = 1, CancellationToken ct = default)
    {
        if (!await actions.HasActionAsync(User, AppActions.EmployeeRecordsView)) return Forbid();
        Search = (search ?? "").Trim();
        if (Search.Length > 120) return BadRequest();
        State = state is "inactive" or "all" ? state : "active";
        PageNumber = Math.Clamp(pageNumber, 1, 1000);
        var query = db.EmployeeProfiles.AsNoTracking();
        if (State == "active") query = query.Where(x => x.IsActive);
        if (State == "inactive") query = query.Where(x => !x.IsActive);
        if (Search.Length > 0)
        {
            var term = Search.ToLowerInvariant();
            query = query.Where(x => x.FullName.ToLower().Contains(term) || (x.EmployeeNumber ?? "").ToLower().Contains(term));
        }
        var rows = await query.OrderBy(x => x.FullName).ThenBy(x => x.UserId)
            .Skip((PageNumber - 1) * PageSize).Take(PageSize + 1)
            .Select(x => new Person(x.UserId, x.FullName, x.EmployeeNumber ?? "", x.Position ?? "", x.IsActive)).ToListAsync(ct);
        People = rows.Take(PageSize).ToList();
        HasMore = rows.Count > PageSize;
        return Page();
    }
}
