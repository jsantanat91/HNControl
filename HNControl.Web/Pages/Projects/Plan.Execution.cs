using System.Security.Claims;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using static HNControl.Web.Services.ProjectWorkspaceConnections;

namespace HNControl.Web.Pages.Projects;

public sealed partial class PlanModel
{
    private IReadOnlyDictionary<long, ProjectPlanExecution> Executions { get; set; } = new Dictionary<long, ProjectPlanExecution>();
    public IReadOnlyList<ProjectPlanExecution> ExecutionHistory { get; private set; } = [];
    public Guid ExecutionRequestId { get; } = Guid.NewGuid();
    public bool HasActualDates => Executions.Values.Any(x => x.ActualStart.HasValue || x.ActualFinish.HasValue);
    public string ActualDateLimit => DateOnly.FromDateTime(AppTime.Today).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    public async Task<IActionResult> OnPostExecutionAsync(Guid id, long packageId, int revision, Guid requestId,
        int executionRevision, DateOnly? actualStart, DateOnly? actualFinish, string? note, string? view, int? pageNumber,
        CancellationToken ct)
    {
        var result = await LoadAsync(id, ct);
        if (result is not null) return result;
        if (!CanEdit) return Forbid();
        var route = new { id, view, pageNumber, month = Month, baselineId = BaselineId, packageId };
        var actor = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var reason = note?.Trim() ?? "";
        var today = DateOnly.FromDateTime(AppTime.Today);
        if (!ModelState.IsValid || packageId <= 0 || requestId == Guid.Empty || executionRevision < 0
            || string.IsNullOrWhiteSpace(actor) || reason.Length > 400 || actualStart > today || actualFinish > today || actualFinish < actualStart)
            return Fail(id, "Revisa las fechas reales. Usa fechas hasta hoy y registra un fin igual o posterior al inicio.", route);
        if (!IsConfigured || Workspace.OpenProjectId is not long externalId)
            return Fail(id, "El vínculo del plan cambió. Carga el expediente de nuevo.", route);

        var previousRequest = await db.Set<ProjectPlanExecution>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == requestId, ct);
        if (previousRequest != null)
            return previousRequest.ProjectId == id && previousRequest.OpenProjectId == externalId
                && previousRequest.WorkPackageId == packageId && previousRequest.ActorUserId == actor
                ? RedirectToPage(null, null, route, "ejecucion")
                : Fail(id, "Esta solicitud ya corresponde a otro registro. Recarga la actividad.", route);
        if (Workspace.Revision != revision)
            return Fail(id, "El expediente cambió. Abre la actividad de nuevo.", route);

        PlanWorkPackage package;
        try { package = await connections.GetPlanWorkPackageAsync(externalId, packageId, ct); }
        catch (Exception ex) when (IsConnectionError(ex, ct)) { return Fail(id, Message(ex), route); }
        var previous = await ExecutionRecords(externalId).Where(x => x.WorkPackageId == packageId)
            .OrderByDescending(x => x.Revision).FirstOrDefaultAsync(ct);
        if ((previous?.Revision ?? 0) != executionRevision)
            return Fail(id, "Otra persona cambió las fechas reales. Revisa la revisión vigente antes de guardar.", route);
        if (previous?.ActualStart == actualStart && previous?.ActualFinish == actualFinish)
            return RedirectToPage(null, null, route, "ejecucion");

        var tracked = await db.Set<ProjectWorkspace>().SingleOrDefaultAsync(x => x.ProjectId == id, ct);
        if (tracked == null || tracked.Revision != revision || tracked.OpenProjectId != externalId || tracked.GoLiveAt.HasValue)
            return Fail(id, "El expediente cambió mientras se verificaba la actividad.", route);
        var actorName = await db.EmployeeProfiles.AsNoTracking().Where(x => x.UserId == actor).Select(x => x.FullName).SingleOrDefaultAsync(ct);
        var saved = new ProjectPlanExecution
        {
            Id = requestId, ProjectId = id, OpenProjectId = externalId, WorkPackageId = packageId, Revision = executionRevision + 1,
            ActivityTitle = LevantamientoSurveyService.Clip(package.Subject, 255),
            ActualStart = actualStart, ActualFinish = actualFinish, RecordedAt = DateTime.UtcNow,
            ActorUserId = actor, Actor = LevantamientoSurveyService.Clip(string.IsNullOrWhiteSpace(actorName) ? User.Identity?.Name ?? actor : actorName, 256),
            Note = reason
        };
        tracked.Revision++;
        tracked.UpdatedAt = saved.RecordedAt;
        db.Add(saved);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            db.Entry(saved).State = EntityState.Detached;
            db.Entry(tracked).State = EntityState.Detached;
            if (await ExecutionRecords(externalId).AnyAsync(x => x.Id == requestId
                && x.WorkPackageId == packageId && x.ActorUserId == actor, ct))
                return RedirectToPage(null, null, route, "ejecucion");
            return Fail(id, "No se pudo guardar la revisión. Recarga la actividad antes de reintentar.", route);
        }
        Notice = "Ejecución registrada.";
        return RedirectToPage(null, null, route, "ejecucion");
    }

    private IQueryable<ProjectPlanExecution> ExecutionRecords(long externalId) => db.Set<ProjectPlanExecution>().AsNoTracking()
        .Where(x => x.ProjectId == Project.Id && x.OpenProjectId == externalId);

    private async Task LoadExecutionsAsync(long externalId, CancellationToken ct)
    {
        var revisions = ExecutionRecords(externalId);
        Executions = await revisions.Where(record => !revisions.Any(next => next.WorkPackageId == record.WorkPackageId
            && next.Revision > record.Revision)).ToDictionaryAsync(record => record.WorkPackageId, ct);
    }

    private async Task LoadExecutionHistoryAsync(long externalId, long packageId, CancellationToken ct) =>
        ExecutionHistory = await ExecutionRecords(externalId).Where(x => x.WorkPackageId == packageId)
            .OrderByDescending(x => x.Revision).Take(10).ToListAsync(ct);
}
