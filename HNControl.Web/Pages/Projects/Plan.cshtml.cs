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
using Npgsql;
using static HNControl.Web.Services.ProjectWorkspaceConnections;

namespace HNControl.Web.Pages.Projects;

public sealed class PlanModel(ApplicationDbContext db, IActionAccessService actions, ProjectWorkspaceConnections connections) : PageModel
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
    public bool Timeline { get; private set; }
    public bool NewPackage { get; private set; }
    public int CurrentPage { get; private set; } = 1;
    public string? ScheduleError { get; private set; }
    public string? EditorError { get; private set; }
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
    }

    public record TimelineActivity(ExternalWorkPackage Package, DateOnly Start, DateOnly Due, string Offset, string Width);
    public DateOnly? TimelineStart { get; private set; }
    public DateOnly? TimelineEnd { get; private set; }
    public IReadOnlyList<TimelineActivity> TimelineActivities { get; private set; } = [];
    public int Unscheduled { get; private set; }

    public async Task<IActionResult> OnGetAsync(Guid id, string? view, int? pageNumber, long? packageId,
        bool newPackage, long? typeId, CancellationToken ct)
    {
        var result = await LoadAsync(id, ct);
        if (result is not null) return result;
        await LoadPlanAsync(view, pageNumber, packageId, newPackage, typeId, ct);
        return Page();
    }

    public async Task<IActionResult> OnPostConnectAsync(Guid id, int revision, long? openProjectId, bool create, CancellationToken ct)
    {
        if (!IsAdmin) return Forbid();
        var result = await LoadAsync(id, ct);
        if (result is not null) return result;
        if (!CanConnect || Workspace.Revision != revision)
            return Fail(id, "Revisa el estado y la conexión del expediente antes de vincular el plan.");
        if (!ModelState.IsValid || !create && openProjectId is not > 0)
            return Fail(id, "Indica un identificador numérico de OpenProject.");

        try
        {
            var remote = create
                ? await connections.CreatePlanProjectAsync(id, Project.Title, Project.Objective, ct)
                : await connections.GetPlanProjectAsync(openProjectId!.Value, ct);
            if (await db.Set<ProjectWorkspace>().AnyAsync(x => x.ProjectId != id && x.OpenProjectId == remote.Id, ct))
                return Fail(id, "Ese plan ya está vinculado a otro expediente de Control.");

            var project = await db.Projects.FirstOrDefaultAsync(x => x.Id == id, ct);
            var record = await db.Set<ProjectWorkspace>().FirstOrDefaultAsync(x => x.ProjectId == id, ct);
            if (project is not { Status: ProjectStatus.Open } || (record?.Revision ?? 0) != revision)
                return Fail(id, "El expediente cambió al vincular el plan. Revisa la última versión.");
            var isNew = record is null;
            record ??= new() { ProjectId = id };
            record.OpenProjectId = remote.Id;
            record.Revision++;
            record.UpdatedAt = DateTime.UtcNow;
            project.UpdatedAt = record.UpdatedAt;
            if (isNew) db.Set<ProjectWorkspace>().Add(record);
            var actor = User.Identity?.Name ?? User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "Usuario interno";
            db.Set<ProjectWorkspaceEvent>().Add(new()
            {
                Id = Guid.NewGuid(), ProjectId = id, CreatedAt = record.UpdatedAt, Actor = actor[..Math.Min(actor.Length, 256)],
                Action = $"{(create ? "Plan creado y vinculado" : "Plan vinculado")} en OpenProject (#{remote.Id})"
            });
            await db.SaveChangesAsync(ct);
            Notice = "Plan vinculado al expediente.";
            return RedirectToPage(null, new { id });
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException
            || ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Fail(id, "El expediente cambió al vincular el plan. Revisa la última versión.");
        }
        catch (Exception ex) when (IsConnectionError(ex, ct))
        {
            return Fail(id, Message(ex));
        }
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
                        input.TypeId, input.StatusId, input.Progress), ct);
                Notice = packageId.HasValue ? "Paquete actualizado." : "Paquete agregado al plan.";
                return RedirectToPage(null, new { id, view, pageNumber, packageId = activityId });
            }
            catch (PlanRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
            {
                return Fail(id, ex.Message, new { id, view, pageNumber, packageId });
            }
            catch (Exception ex) when (IsConnectionError(ex, ct))
            {
                error = Message(ex);
            }
        }

        await LoadPlanAsync(view, pageNumber, packageId, !packageId.HasValue, input.TypeId, ct);
        if (packageId.HasValue && Selected is not null && Selected.LockVersion != lockVersion)
            return Fail(id, "El paquete cambió en OpenProject. Revisa la versión actual antes de volver a guardar.",
                new { id, view, pageNumber, packageId });
        Input = input;
        EditorError = error;
        return Page();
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
        Timeline = view == "cronograma";
        CurrentPage = Math.Clamp(pageNumber ?? 1, 1, 10000);
        NewPackage = newPackage && CanEdit && !packageId.HasValue;
        if (!IsConfigured || Workspace.OpenProjectId is not long externalId) return;
        try
        {
            Schedule = await connections.GetSchedulePageAsync(externalId, CurrentPage, ct);
            if (Timeline) PrepareTimeline(Schedule);
        }
        catch (Exception ex) when (IsConnectionError(ex, ct))
        {
            ScheduleError = Message(ex);
        }
        if (packageId.HasValue)
        {
            try { Selected = await connections.GetPlanWorkPackageAsync(externalId, packageId.Value, ct); }
            catch (Exception ex) when (IsConnectionError(ex, ct)) { EditorError = Message(ex); }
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
                DueDate = activity.DueDate, TypeId = activity.TypeId, StatusId = activity.StatusId, Progress = activity.Progress
            };
        }
        catch (Exception ex) when (IsConnectionError(ex, ct))
        {
            EditorError = Message(ex);
        }
    }

    private void PrepareTimeline(ExternalSchedule schedule)
    {
        var spans = schedule.Items.Select(x => new
        {
            Package = x,
            Start = Date(x.Start) ?? Date(x.Due),
            Due = Date(x.Due) ?? Date(x.Start)
        }).Where(x => x.Start.HasValue && x.Due >= x.Start).OrderBy(x => x.Start).ToList();
        Unscheduled = schedule.Items.Count - spans.Count;
        if (spans.Count == 0) return;
        TimelineStart = spans.Min(x => x.Start);
        TimelineEnd = spans.Max(x => x.Due);
        var first = TimelineStart!.Value.DayNumber;
        var days = TimelineEnd!.Value.DayNumber - first + 1;
        TimelineActivities = spans.Select(x =>
        {
            var start = x.Start!.Value;
            var due = x.Due!.Value;
            return new TimelineActivity(x.Package, start, due,
                Percent((start.DayNumber - first) * 100d / days),
                Percent((due.DayNumber - start.DayNumber + 1) * 100d / days));
        }).ToList();
    }

    public static DateOnly? Date(string raw) => DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture,
        DateTimeStyles.None, out var date) ? date : null;
    public static string Percent(double value) => value.ToString("0.####", CultureInfo.InvariantCulture) + "%";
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
