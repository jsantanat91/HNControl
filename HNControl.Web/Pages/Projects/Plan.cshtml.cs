using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using static HNControl.Web.Services.ProjectWorkspaceConnections;

namespace HNControl.Web.Pages.Projects;

public sealed partial class PlanModel(ApplicationDbContext db, IActionAccessService actions, ProjectWorkspaceConnections connections) : PageModel
{
    public Project Project { get; private set; } = default!;
    public ProjectWorkspace Workspace { get; private set; } = default!;
    public ExternalSchedule? Schedule { get; private set; }
    public PlanForm? Editor { get; private set; }
    public PlanWorkPackage? Selected { get; private set; }
    public ActivityInput Input { get; private set; } = new();
    public bool CanEdit { get; private set; }
    public bool CanConnect => IsAdmin && CanEdit && IsConfigured && !Workspace.OpenProjectId.HasValue;
    public bool IsConfigured => connections.CanReadSchedule;
    public bool IsAdmin => AppRoles.IsGlobalAdmin(User);
    public bool Timeline => View == "cronograma";
    public bool Calendar => View == "calendario";
    public bool DatedView => Timeline || Calendar;
    public string View { get; private set; } = "lista";
    public bool NewPackage { get; private set; }
    public bool CanDelete => IsAdmin && CanEdit && Selected is { CanDelete: true, HasChildren: false, LockVersion: not null };
    public int CurrentPage { get; private set; } = 1;
    public string? ScheduleError { get; private set; }
    public string? EditorError { get; private set; }
    [BindProperty(SupportsGet = true)] public string? Month { get; set; }
    [BindProperty(SupportsGet = true)] public DateOnly? ScheduledDate { get; set; }
    [TempData] public string? Notice { get; set; }
    [TempData] public string? Error { get; set; }

    public class ActivityInput
    {
        [StringLength(255, ErrorMessage = "Usa hasta 255 caracteres en el nombre.")] public string? Subject { get; set; }
        [StringLength(24000, ErrorMessage = "Usa hasta 24,000 caracteres en la descripción.")] public string? Description { get; set; }
        [DataType(DataType.Date)] public DateOnly? StartDate { get; set; }
        [DataType(DataType.Date)] public DateOnly? DueDate { get; set; }
        [Range(0, 100, ErrorMessage = "Indica un avance de 0 a 100.")] public int? Progress { get; set; }
        public long? StatusId { get; set; }
        public long? TypeId { get; set; }
        public long? AssigneeId { get; set; }
        public bool? ScheduleManually { get; set; }
    }

    public record TimelineActivity(ExternalWorkPackage Package, DateOnly Start, DateOnly Due, int FromColumn, int DayCount);
    public record CalendarDay(DateOnly? Date, bool Today, IReadOnlyList<TimelineActivity> Activities);
    public DateOnly MonthStart { get; private set; }
    public DateOnly MonthEnd { get; private set; }
    public string MonthKey => MonthStart.ToString("yyyy-MM", CultureInfo.InvariantCulture);
    public string TodayMonth => AppTime.Today.ToString("yyyy-MM", CultureInfo.InvariantCulture);
    public string? PreviousMonth => MonthStart == DateOnly.MinValue ? null : MonthStart.AddMonths(-1).ToString("yyyy-MM", CultureInfo.InvariantCulture);
    public string? NextMonth => MonthStart == new DateOnly(9999, 12, 1) ? null : MonthStart.AddMonths(1).ToString("yyyy-MM", CultureInfo.InvariantCulture);
    public IReadOnlyList<CalendarDay> CalendarDays { get; private set; } = [];
    public IReadOnlyList<TimelineActivity> TimelineActivities { get; private set; } = [];
    public IReadOnlyList<ExternalWorkPackage> Unscheduled { get; private set; } = [];
    public IReadOnlyList<PlanActivity> RecentActivities { get; private set; } = [];
    public string? ActivityHistoryError { get; private set; }
    public IReadOnlyList<PlanDependency> Dependencies { get; private set; } = [];
    public IReadOnlyDictionary<long, ExternalWorkPackage> DependencyPackages { get; private set; } =
        new Dictionary<long, ExternalWorkPackage>();
    public string? DependencyError { get; private set; }

    public async Task<IActionResult> OnGetAsync(Guid id, string? view, int? pageNumber, long? packageId,
        bool newPackage, long? typeId, CancellationToken ct)
    {
        var result = await LoadAsync(id, ct);
        if (result is not null) return result;
        await LoadPlanAsync(view, pageNumber, packageId, newPackage, typeId, ct);
        return Page();
    }

    public async Task<IActionResult> OnPostConnectAsync(Guid id, string? returnTo,
        [FromServices] ProjectWorkspaceProvisioner provisioner, CancellationToken ct)
    {
        if (!IsAdmin) return Forbid();
        var result = await LoadAsync(id, ct);
        if (result is not null) return result;
        if (!CanEdit) return Forbid();

        var actor = User.Identity?.Name ?? User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "Usuario interno";
        var state = await provisioner.PreparePlanAsync(id, actor, ct);
        if (state == ProjectWorkspaceProvisioner.State.Ready)
            Notice = "Plan privado preparado.";
        else if (state == ProjectWorkspaceProvisioner.State.NotConfigured)
            Error = "La conexión del plan de trabajo está pendiente de configuración.";
        else
            Error = "No se pudo preparar el plan. Reintenta desde el expediente.";

        return returnTo == "workspace"
            ? RedirectToPage("./Workspace", null, new { id }, "plan-resumen")
            : RedirectToPage(null, new { id });
    }

    public async Task<IActionResult> OnPostActivityAsync(Guid id, int revision, long? packageId, int? lockVersion,
        string? view, int? pageNumber, ActivityInput input, CancellationToken ct)
    {
        var result = await LoadAsync(id, ct);
        if (result is not null) return result;
        if (!CanEdit) return Forbid();
        if (!IsConfigured || Workspace.OpenProjectId is not long externalId || revision != Workspace.Revision)
            return Fail(id, "El vínculo del plan cambió. Carga el expediente de nuevo.");
        var error = ModelState.Values.SelectMany(x => x.Errors).Select(x => x.ErrorMessage)
            .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));
        if (!ModelState.IsValid || input.DueDate < input.StartDate)
            error ??= "Revisa el avance y las fechas de inicio y fin.";

        if (error is null)
        {
            try
            {
                var activityId = await connections.SaveWorkPackageAsync(externalId, packageId, lockVersion,
                    new(input.Subject?.Trim() ?? "", input.Description ?? "", input.StartDate, input.DueDate,
                        input.TypeId, input.StatusId, input.Progress, input.AssigneeId, input.ScheduleManually), ct);
                Notice = packageId.HasValue ? "Paquete actualizado." : "Paquete agregado al plan.";
                return RedirectToPage(null, new { id, view, pageNumber, month = Month, baselineId = BaselineId, packageId = activityId });
            }
            catch (PlanRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
            {
                return Fail(id, ex.Message, new { id, view, pageNumber, month = Month, baselineId = BaselineId, packageId });
            }
            catch (Exception ex) when (IsConnectionError(ex, ct))
            {
                error = Message(ex);
            }
        }

        await LoadPlanAsync(view, pageNumber, packageId, !packageId.HasValue, input.TypeId, ct);
        if (packageId.HasValue && Selected is not null && Selected.LockVersion != lockVersion)
            return Fail(id, "El paquete cambió en OpenProject. Revisa la versión actual antes de volver a guardar.",
                new { id, view, pageNumber, month = Month, baselineId = BaselineId, packageId });
        Input = input;
        EditorError = error;
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync(Guid id, int revision, long packageId, int lockVersion,
        string? view, int? pageNumber, bool confirmed, CancellationToken ct)
    {
        if (!IsAdmin) return Forbid();
        var result = await LoadAsync(id, ct);
        if (result is not null) return result;
        if (!CanEdit) return Forbid();
        var route = new { id, view, pageNumber, month = Month };
        if (!IsConfigured || Workspace.OpenProjectId is not long externalId || revision != Workspace.Revision)
            return Fail(id, "El vínculo del plan cambió. Carga el expediente de nuevo.", route);
        if (!ModelState.IsValid || packageId <= 0 || lockVersion < 0 || !confirmed)
            return Fail(id, "Confirma la eliminación de la actividad.", route);
        try
        {
            await connections.DeleteWorkPackageAsync(externalId, packageId, lockVersion, ct);
            Notice = "Actividad eliminada del plan.";
        }
        catch (Exception ex) when (IsConnectionError(ex, ct))
        {
            return Fail(id, Message(ex), new { id, view, pageNumber, month = Month, packageId });
        }
        return RedirectToPage(null, route);
    }

    public async Task<IActionResult> OnPostDependencyAsync(Guid id, int revision, long packageId, string operation,
        long? predecessorId, long? relationId, int? lag, int? originalLag, bool confirmed, string? view, int? pageNumber,
        CancellationToken ct)
    {
        var result = await LoadAsync(id, ct);
        if (result is not null) return result;
        if (!CanEdit) return Forbid();
        var route = new { id, view, pageNumber, month = Month, baselineId = BaselineId, packageId };
        if (!IsConfigured || Workspace.OpenProjectId is not long externalId || revision != Workspace.Revision)
            return Fail(id, "El vínculo del plan cambió. Carga el expediente de nuevo.", route);
        if (!ModelState.IsValid || packageId <= 0)
            return Fail(id, "Revisa la actividad y los días de espera.", route);
        try
        {
            switch (operation)
            {
                case "add" when predecessorId is > 0 && lag is >= 0:
                    await connections.CreateDependencyAsync(externalId, packageId, predecessorId.Value, lag.Value, ct);
                    Notice = "Dependencia guardada.";
                    break;
                case "update" when relationId is > 0 && originalLag is >= 0 && lag is >= 0:
                    await connections.ChangeDependencyAsync(externalId, packageId, relationId.Value, originalLag.Value, lag.Value, ct);
                    Notice = "Días de espera actualizados.";
                    break;
                case "remove" when relationId is > 0 && originalLag is >= 0 && confirmed:
                    await connections.ChangeDependencyAsync(externalId, packageId, relationId.Value, originalLag.Value, null, ct);
                    Notice = "Dependencia retirada.";
                    break;
                default:
                    return Fail(id, "Revisa la relación y confirma si deseas retirarla.", route);
            }
        }
        catch (Exception ex) when (IsConnectionError(ex, ct)) { return Fail(id, Message(ex), route); }
        return RedirectToPage(null, null, route, "paquete");
    }

    private async Task<IActionResult?> LoadAsync(Guid id, CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking().Include(x => x.Client).FirstOrDefaultAsync(x => x.Id == id, ct);
        if (project is null) return NotFound();
        var canManage = IsAdmin || await actions.HasActionAsync(User, AppActions.ProjectsEdit);
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!canManage && (string.IsNullOrEmpty(userId) || project.AssignedUserId != userId))
            return Forbid();
        Project = project;
        CanEdit = canManage && project.Status == ProjectStatus.Open;
        Workspace = await db.Set<ProjectWorkspace>().AsNoTracking().FirstOrDefaultAsync(x => x.ProjectId == id, ct)
            ?? new() { ProjectId = id };
        return null;
    }

    private async Task LoadPlanAsync(string? view, int? pageNumber, long? packageId, bool newPackage, long? typeId,
        CancellationToken ct)
    {
        View = view is "cronograma" or "calendario" ? view : "lista";
        var date = Date(Month + "-01") ?? DateOnly.FromDateTime(AppTime.Today);
        MonthStart = new DateOnly(date.Year, date.Month, 1);
        MonthEnd = new DateOnly(date.Year, date.Month, DateTime.DaysInMonth(date.Year, date.Month));
        CurrentPage = Math.Clamp(pageNumber ?? 1, 1, 10000);
        NewPackage = newPackage && CanEdit && !packageId.HasValue;
        if (!IsConfigured || Workspace.OpenProjectId is not long externalId) return;
        try
        {
            Schedule = DatedView ? await connections.GetScheduleForAgendaAsync(externalId, ct)
                : await connections.GetSchedulePageAsync(externalId, CurrentPage, ct);
            if (DatedView) PrepareAgenda(Schedule);
        }
        catch (Exception ex) when (IsConnectionError(ex, ct))
        {
            ScheduleError = Message(ex);
        }
        if (Timeline)
        {
            await LoadExecutionsAsync(externalId, ct);
            await LoadBaselinesAsync(externalId, ct);
        }
        if (packageId.HasValue)
        {
            try { Selected = await connections.GetPlanWorkPackageAsync(externalId, packageId.Value, ct); }
            catch (Exception ex) when (IsConnectionError(ex, ct)) { EditorError = Message(ex); }
        }
        if (Selected is not null)
        {
            await LoadExecutionHistoryAsync(externalId, Selected.Id, ct);
            try { RecentActivities = await connections.GetRecentPlanActivitiesAsync(Selected, IsAdmin, ct); }
            catch (Exception ex) when (IsConnectionError(ex, ct))
            {
                ActivityHistoryError = "No se pudo consultar el historial de esta actividad en OpenProject.";
            }
            try
            {
                var plan = Schedule != null && (DatedView || (CurrentPage == 1 && Schedule.Total <= 50))
                    ? Schedule : await connections.GetScheduleForAgendaAsync(externalId, ct);
                DependencyPackages = plan.Items.Where(x => x.Id > 0).DistinctBy(x => x.Id).ToDictionary(x => x.Id);
                Dependencies = (await connections.GetPlanDependenciesAsync(Selected, ct))
                    .Where(x => DependencyPackages.ContainsKey(x.OtherPackage(Selected.Id))).ToList();
            }
            catch (Exception ex) when (IsConnectionError(ex, ct))
            {
                DependencyError = "No se pudieron consultar las dependencias de esta actividad en OpenProject.";
            }
        }
        if (!CanEdit || !NewPackage && Selected is null) return;
        try
        {
            Editor = await connections.GetPlanFormAsync(externalId, Selected?.Id, typeId, ct);
            var activity = Editor.Package;
            Selected = Selected is null ? null : activity;
            Input = new()
            {
                Subject = activity.Subject, Description = activity.Description, StartDate = activity.StartDate,
                DueDate = activity.DueDate, TypeId = activity.TypeId, StatusId = activity.StatusId, Progress = activity.Progress,
                AssigneeId = activity.AssigneeId ?? (string.IsNullOrWhiteSpace(activity.Assignee) ? 0 : null),
                ScheduleManually = activity.ScheduleManually
            };
            if (NewPackage && ScheduledDate.HasValue)
            {
                if (Editor.EditStart || Editor.EditMilestoneDate) Input.StartDate = ScheduledDate;
                if (Editor.EditDue) Input.DueDate = ScheduledDate;
            }
        }
        catch (Exception ex) when (IsConnectionError(ex, ct))
        {
            EditorError = Message(ex);
        }
    }

    private void PrepareAgenda(ExternalSchedule schedule)
    {
        var spans = schedule.Items.Select(package => new
        {
            Package = package,
            Start = Date(package.Start) ?? Date(package.Due),
            Due = Date(package.Due) ?? Date(package.Start)
        }).ToList();
        Unscheduled = spans.Where(span => !span.Start.HasValue || span.Due < span.Start)
            .Select(span => span.Package).OrderBy(package => package.Subject).ToList();
        TimelineActivities = spans.Where(span => span.Start <= MonthEnd && span.Due >= MonthStart && span.Due >= span.Start)
            .OrderBy(span => span.Start).ThenBy(span => span.Package.Subject).Select(span =>
        {
            var start = span.Start!.Value;
            var due = span.Due!.Value;
            var clippedStart = start < MonthStart ? MonthStart : start;
            var clippedDue = due > MonthEnd ? MonthEnd : due;
            return new TimelineActivity(span.Package, start, due, clippedStart.Day, clippedDue.Day - clippedStart.Day + 1);
        }).ToList();
        if (!Calendar) return;

        var lead = ((int)MonthStart.DayOfWeek + 6) % 7;
        var cells = ((lead + MonthEnd.Day + 6) / 7) * 7;
        var today = DateOnly.FromDateTime(AppTime.Today);
        CalendarDays = Enumerable.Range(0, cells).Select(i =>
        {
            var day = i - lead + 1;
            if (day < 1 || day > MonthEnd.Day) return new CalendarDay(null, false, []);
            var dayDate = MonthStart.AddDays(day - 1);
            return new CalendarDay(dayDate, dayDate == today,
                TimelineActivities.Where(activity => activity.Start <= dayDate && activity.Due >= dayDate).ToList());
        }).ToList();
    }

    public static DateOnly? Date(string raw) => DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture,
        DateTimeStyles.None, out var date) ? date : null;
    private IActionResult Fail(Guid id, string error, object? route = null)
    {
        Error = error;
        return RedirectToPage(null, route ?? new { id });
    }

    private static bool IsConnectionError(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or JsonException
            or InvalidOperationException or KeyNotFoundException or FormatException;

    private static string Message(Exception ex) => ex is PlanRequestException request ? request.Message
        : "No se pudo consultar OpenProject. Verifica que el servidor y la cuenta de integración estén disponibles.";
}
