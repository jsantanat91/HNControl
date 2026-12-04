using System.Security.Claims;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Pages.Projects;

public sealed class IndexModel(ApplicationDbContext db, IActionAccessService actions) : PageModel
{
    private const string HistoryScope = "historial";
    [BindProperty(SupportsGet = true)] public string? Scope { get; set; }
    [BindProperty(SupportsGet = true)] public string? Search { get; set; }
    [BindProperty(SupportsGet = true)] public Guid? ClientId { get; set; }
    [BindProperty(SupportsGet = true)] public string? Status { get; set; }
    [BindProperty(SupportsGet = true)] public DateOnly? DateFrom { get; set; }
    [BindProperty(SupportsGet = true)] public DateOnly? DateTo { get; set; }
    [BindProperty(SupportsGet = true)] public int PageNumber { get; set; } = 1;

    public const int PageSize = 18;
    public bool IsHistory => Scope == HistoryScope;
    public bool CanCreate { get; private set; }
    public int TotalCount { get; private set; }
    public int TotalPages => Math.Max(1, (int)Math.Ceiling(TotalCount / (double)PageSize));
    public Summary Totals { get; private set; } = new(0, 0, 0, 0);
    public List<Row> Rows { get; private set; } = [];
    public List<ClientOption> Clients { get; private set; } = [];

    public sealed record Row(Guid Id, string Title, string ClientName, string? Responsible, DateTime StartDate,
        DateTime DeliveryDate, ProjectStatus Status, bool IsOverdue, bool HasPlan, bool WentLive);
    public sealed record ClientOption(Guid Id, string Name);
    public sealed record Summary(int Active, int Overdue, int Linked, int Closed);

    public async Task OnGetAsync(CancellationToken ct)
    {
        Scope = IsHistory ? HistoryScope : null;
        Search = Search?.Trim();
        Search = Search is { Length: > 120 } ? Search[..120] : Search;
        Status = Status is "activo" or "cerrado" or "atrasado" ? Status : null;
        CanCreate = AppRoles.IsGlobalAdmin(User);

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var visible = db.Projects.AsNoTracking();
        if (!CanCreate && !await actions.HasActionAsync(User, AppActions.ProjectsEdit))
            visible = string.IsNullOrEmpty(userId) ? visible.Where(_ => false) : visible.Where(p => p.AssignedUserId == userId);

        var workspaces = db.Set<ProjectWorkspace>().AsNoTracking();
        var scoped = from project in visible
                     join workspace in workspaces on project.Id equals workspace.ProjectId into matches
                     from workspace in matches.DefaultIfEmpty()
                     where IsHistory ? workspace == null : workspace != null
                     select new { Project = project, Workspace = workspace };

        Clients = await scoped.Where(x => x.Project.Client != null)
            .Select(x => new { x.Project.ClientId, x.Project.Client!.Name })
            .Distinct().OrderBy(x => x.Name)
            .Select(x => new ClientOption(x.ClientId, x.Name)).ToListAsync(ct);

        if (ClientId.HasValue) scoped = scoped.Where(x => x.Project.ClientId == ClientId.Value);
        if (!string.IsNullOrEmpty(Search))
        {
            var term = Search.ToLowerInvariant();
            scoped = scoped.Where(x => x.Project.Title.ToLower().Contains(term) ||
                (x.Project.Client != null && x.Project.Client.Name.ToLower().Contains(term)));
        }
        if (DateFrom is { } from) scoped = scoped.Where(x => x.Project.StartDate >= UtcDate(from));
        if (DateTo is { } to && to != DateOnly.MaxValue)
        {
            var exclusive = UtcDate(to.AddDays(1));
            scoped = scoped.Where(x => x.Project.StartDate < exclusive);
        }

        var today = DateTime.SpecifyKind(AppTime.Today, DateTimeKind.Utc);
        Totals = await scoped.GroupBy(_ => 1).Select(g => new Summary(
            g.Count(x => x.Project.Status == ProjectStatus.Open),
            g.Count(x => x.Project.Status == ProjectStatus.Open && x.Project.EstimatedEndDate < today),
            g.Count(x => x.Workspace != null && x.Workspace.OpenProjectId != null),
            g.Count(x => x.Project.Status == ProjectStatus.Closed)))
            .SingleOrDefaultAsync(ct) ?? new(0, 0, 0, 0);

        var results = Status switch
        {
            "activo" => scoped.Where(x => x.Project.Status == ProjectStatus.Open),
            "cerrado" => scoped.Where(x => x.Project.Status == ProjectStatus.Closed),
            "atrasado" => scoped.Where(x => x.Project.Status == ProjectStatus.Open && x.Project.EstimatedEndDate < today),
            _ => scoped
        };
        TotalCount = await results.CountAsync(ct);
        PageNumber = Math.Clamp(PageNumber, 1, TotalPages);

        Rows = await results.OrderBy(x => x.Project.Status)
            .ThenByDescending(x => x.Project.UpdatedAt).ThenBy(x => x.Project.Id)
            .Skip((PageNumber - 1) * PageSize).Take(PageSize)
            .Select(x => new Row(
                x.Project.Id, x.Project.Title, x.Project.Client != null ? x.Project.Client.Name : "Sin cliente",
                x.Project.AssignedEmployee != null ? x.Project.AssignedEmployee.FullName : null,
                x.Project.StartDate, x.Project.EstimatedEndDate, x.Project.Status,
                x.Project.Status == ProjectStatus.Open && x.Project.EstimatedEndDate < today,
                x.Workspace != null && x.Workspace.OpenProjectId != null,
                x.Workspace != null && x.Workspace.GoLiveAt != null))
            .ToListAsync(ct);
    }

    private static DateTime UtcDate(DateOnly date) => date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
}
