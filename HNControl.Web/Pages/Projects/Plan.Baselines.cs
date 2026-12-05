using System.Security.Claims;
using System.Text.Json;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using static HNControl.Web.Services.ProjectWorkspaceConnections;

namespace HNControl.Web.Pages.Projects;

public sealed partial class PlanModel
{
    [BindProperty(SupportsGet = true)] public Guid? BaselineId { get; set; }
    public IReadOnlyList<BaselineSummary> Baselines { get; private set; } = [];
    public BaselineSummary? ActiveBaseline { get; private set; }
    public IReadOnlyList<ComparisonActivity> Comparison { get; private set; } = [];
    public string? BaselineError { get; private set; }
    public Guid BaselineRequestId { get; } = Guid.NewGuid();
    public bool CanCaptureBaseline => IsAdmin && CanEdit && Schedule != null && Workspace.OpenProjectId.HasValue;
    public bool HasBaselineComparison => ActiveBaseline != null && BaselineError == null;
    public bool HasComparison => HasBaselineComparison || HasActualDates;
    public bool HasCompleteSchedule => Schedule is { } current && current.Items.Count == current.Total;

    public sealed record BaselineSummary(Guid Id, int Revision, long OpenProjectId, DateTime CapturedAt, string Actor, string Reason);
    public sealed record ComparisonBar(int StartColumn, int Days);
    public sealed record ComparisonActivity(long Id, string Subject, bool InBaseline, bool InCurrent, int? Progress,
        DateOnly? BaselineStart, DateOnly? BaselineDue, DateOnly? CurrentStart, DateOnly? CurrentDue,
        DateOnly? ActualStart, DateOnly? ActualFinish, ComparisonBar? BaselineBar, ComparisonBar? CurrentBar, ComparisonBar? ActualBar)
    {
        public int? EndDelta => Difference(BaselineDue, CurrentDue);
        public int? ActualStartDelta => Difference(BaselineStart, ActualStart);
        public int? ActualFinishDelta => Difference(BaselineDue, ActualFinish);
        private static int? Difference(DateOnly? baseline, DateOnly? value) =>
            baseline is { } approved && value is { } recorded ? recorded.DayNumber - approved.DayNumber : null;
    }

    public async Task<IActionResult> OnPostBaselineAsync(Guid id, Guid requestId, int revision, string? reason,
        bool confirmed, CancellationToken ct)
    {
        if (!IsAdmin) return Forbid();
        var result = await LoadAsync(id, ct);
        if (result is not null) return result;
        if (!CanEdit) return Forbid();
        var route = new { id, view = "cronograma", month = Month };
        var actorId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var cleanReason = reason?.Trim();
        if (!ModelState.IsValid || requestId == Guid.Empty || !confirmed || string.IsNullOrWhiteSpace(actorId)
            || cleanReason is not { Length: > 0 and <= 400 })
            return Fail(id, "Confirma la aprobación y captura un motivo de hasta 400 caracteres.", route);

        var existing = await db.Set<ProjectPlanBaseline>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == requestId, ct);
        if (existing != null)
            return existing.ProjectId == id && existing.ActorUserId == actorId
                ? RedirectToPage(null, new { id, view = "cronograma", month = Month, baselineId = existing.Id })
                : Fail(id, "Esta solicitud ya corresponde a otra revisión. Recarga el cronograma.", route);
        if (!IsConfigured || Workspace.OpenProjectId is not long externalId || revision != Workspace.Revision)
            return Fail(id, "El vínculo del plan cambió. Carga el expediente de nuevo.", route);

        ExternalSchedule schedule;
        try { schedule = await connections.GetScheduleForAgendaAsync(externalId, ct); }
        catch (Exception ex) when (IsConnectionError(ex, ct)) { return Fail(id, Message(ex), route); }
        if (schedule.Items.Count != schedule.Total || schedule.Items.Any(item => item.Id <= 0))
            return Fail(id, "La lectura del cronograma quedó incompleta. Reintenta para aprobar el plan completo.", route);
        var snapshot = schedule.Items.Select(activity => new ProjectBaselineActivity(activity.Id, activity.Subject,
            Date(activity.Start), Date(activity.Due))).ToList();
        if (!snapshot.Any(activity => (activity.Start.HasValue || activity.Due.HasValue) && !(activity.Due < activity.Start)))
            return Fail(id, "Programa al menos una actividad para aprobar la línea base.", route);

        var tracked = await db.Set<ProjectWorkspace>().SingleOrDefaultAsync(w => w.ProjectId == id, ct);
        if (tracked == null || tracked.Revision != revision || tracked.OpenProjectId != externalId || tracked.GoLiveAt.HasValue)
            return Fail(id, "El expediente cambió mientras se consultaba el cronograma. Revisa el plan y vuelve a aprobar.", route);
        var latest = await db.Set<ProjectPlanBaseline>().Where(x => x.ProjectId == id).MaxAsync(x => (int?)x.Revision, ct) ?? 0;
        var displayName = await db.EmployeeProfiles.AsNoTracking().Where(employee => employee.UserId == actorId)
            .Select(employee => employee.FullName).SingleOrDefaultAsync(ct);
        var baseline = new ProjectPlanBaseline
        {
            Id = requestId, ProjectId = id, OpenProjectId = externalId, Revision = latest + 1, CapturedAt = DateTime.UtcNow,
            ActorUserId = actorId, Actor = LevantamientoSurveyService.Clip(string.IsNullOrWhiteSpace(displayName)
                ? User.Identity?.Name ?? actorId : displayName, 256),
            Reason = cleanReason, ActivitiesJson = JsonSerializer.Serialize(snapshot)
        };
        tracked.Revision++;
        tracked.UpdatedAt = baseline.CapturedAt;
        db.Add(baseline);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            db.Entry(baseline).State = EntityState.Detached;
            db.Entry(tracked).State = EntityState.Detached;
            if (await db.Set<ProjectPlanBaseline>().AsNoTracking()
                .AnyAsync(x => x.Id == requestId && x.ProjectId == id && x.ActorUserId == actorId, ct))
                return RedirectToPage(null, new { id, view = "cronograma", month = Month, baselineId = requestId });
            return Fail(id, "No se pudo guardar la revisión. Recarga el cronograma antes de reintentar.", route);
        }
        Notice = $"Línea base {baseline.Revision} aprobada.";
        return RedirectToPage(null, new { id, view = "cronograma", month = Month, baselineId = baseline.Id });
    }

    private async Task LoadBaselinesAsync(long openProjectId, CancellationToken ct)
    {
        var records = db.Set<ProjectPlanBaseline>().AsNoTracking().Where(x => x.ProjectId == Project.Id);
        Baselines = await records.OrderByDescending(x => x.Revision)
            .Select(x => new BaselineSummary(x.Id, x.Revision, x.OpenProjectId, x.CapturedAt, x.Actor, x.Reason)).ToListAsync(ct);
        ActiveBaseline = BaselineId.HasValue
            ? Baselines.FirstOrDefault(x => x.Id == BaselineId)
            : Baselines.FirstOrDefault(x => x.OpenProjectId == openProjectId);
        if (BaselineId.HasValue && ActiveBaseline == null) BaselineError = "No se encontró esa línea base para el proyecto.";
        if (ActiveBaseline != null && ActiveBaseline.OpenProjectId != openProjectId)
            BaselineError = "Esta revisión pertenece a un vínculo anterior de OpenProject.";
        if (Schedule != null && !HasCompleteSchedule)
            ScheduleError ??= "La lectura del cronograma vigente quedó incompleta. Recarga para comparar toda la programación.";
        IReadOnlyList<ProjectBaselineActivity> snapshot = [];
        if (ActiveBaseline is { } active && active.OpenProjectId == openProjectId)
        {
            BaselineId = active.Id;
            var stored = await records.SingleOrDefaultAsync(x => x.Id == active.Id, ct);
            try { if (stored != null) snapshot = stored.ReadActivities(); }
            catch (JsonException) { BaselineError = "No se pudo leer la captura de esta revisión."; }
        }
        if (HasComparison) PrepareComparison(snapshot, Schedule?.Items ?? []);
    }

    private void PrepareComparison(IReadOnlyList<ProjectBaselineActivity> baseline, IReadOnlyList<ExternalWorkPackage> packages)
    {
        var captured = baseline.DistinctBy(x => x.Id).ToDictionary(x => x.Id);
        var current = packages.DistinctBy(x => x.Id).ToDictionary(x => x.Id);
        Comparison = captured.Keys.Union(current.Keys).Union(Executions.Keys).Select(id =>
        {
            captured.TryGetValue(id, out var prior);
            current.TryGetValue(id, out var live);
            Executions.TryGetValue(id, out var actual);
            var liveStart = Date(live?.Start ?? "");
            var liveDue = Date(live?.Due ?? "");
            return new ComparisonActivity(id, live?.Subject ?? prior?.Subject ?? actual?.ActivityTitle ?? "", prior != null, live != null, live?.Progress,
                prior?.Start, prior?.Due, liveStart, liveDue, actual?.ActualStart, actual?.ActualFinish,
                ClipBar(prior?.Start, prior?.Due), ClipBar(liveStart, liveDue), ClipBar(actual?.ActualStart, actual?.ActualFinish));
        }).Where(entry => entry.BaselineBar != null || entry.CurrentBar != null || entry.ActualBar != null)
            .OrderBy(entry => Math.Min(entry.BaselineBar?.StartColumn ?? 32,
                Math.Min(entry.CurrentBar?.StartColumn ?? 32, entry.ActualBar?.StartColumn ?? 32)))
            .ThenBy(entry => entry.Subject).ToList();
    }

    private ComparisonBar? ClipBar(DateOnly? start, DateOnly? due)
    {
        var first = start ?? due;
        var last = due ?? start;
        if (first is not { } begin || last is not { } end || end < begin || begin > MonthEnd || end < MonthStart) return null;
        var visibleStart = begin > MonthStart ? begin.Day : 1;
        var visibleEnd = end < MonthEnd ? end.Day : MonthEnd.Day;
        return new ComparisonBar(visibleStart, visibleEnd - visibleStart + 1);
    }
}
