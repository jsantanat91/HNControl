using System.Text.Json;
using System.Xml;
using System.Data.Common;
using HNControl.Web.Data;
using HNControl.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Services;

/// <summary>Prepara los servicios privados de un proyecto guardado y recupera los vínculos al reintentar.</summary>
public sealed class ProjectWorkspaceProvisioner(
    ApplicationDbContext db,
    ProjectWorkspaceConnections planning,
    NextcloudProjectDocuments documents,
    ILogger<ProjectWorkspaceProvisioner> logger)
{
    private static readonly TimeSpan ServiceTimeout = TimeSpan.FromSeconds(12);

    public async Task<Preparation> PrepareAsync(Guid projectId, string actor, CancellationToken ct)
    {
        var plan = PreparePlanAsync(projectId, actor, ct);
        var folders = PrepareDocumentsAsync(projectId, ct);
        await Task.WhenAll(plan, folders);
        return new(await plan, await folders);
    }

    public async Task<State> PreparePlanAsync(Guid projectId, string actor, CancellationToken ct)
    {
        if (!planning.CanReadSchedule) return State.NotConfigured;
        try
        {
            var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == projectId, ct);
            if (project is null || project.Status != ProjectStatus.Open) return State.Closed;

            var workspaces = db.Set<ProjectWorkspace>();
            if (await workspaces.AnyAsync(w => w.ProjectId == projectId && w.OpenProjectId.HasValue, ct)) return State.Ready;

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(ServiceTimeout);
            var plan = await planning.CreatePlanProjectAsync(projectId, project.Title, project.Objective, deadline.Token);
            // A project may be closed, or prepared by another request, while the remote API responds.
            project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == projectId, ct);
            if (project is null || project.Status != ProjectStatus.Open) return State.Closed;

            var workspace = await workspaces.FirstOrDefaultAsync(w => w.ProjectId == projectId, ct);
            if (workspace?.OpenProjectId.HasValue == true) return State.Ready;
            if (await workspaces.AnyAsync(w => w.ProjectId != projectId && w.OpenProjectId == plan.Id, ct))
                return State.Pending;
            if (workspace is null)
            {
                workspace = new ProjectWorkspace { ProjectId = projectId };
                db.Add(workspace);
            }
            var now = DateTime.UtcNow;
            workspace.OpenProjectId = plan.Id;
            workspace.Revision++;
            workspace.UpdatedAt = now;
            db.Add(new ProjectWorkspaceEvent
            {
                Id = Guid.NewGuid(),
                ProjectId = projectId,
                Actor = actor[..Math.Min(actor.Length, 256)],
                Action = "Plan privado preparado",
                CreatedAt = now
            });
            await db.SaveChangesAsync(ct);
            return State.Ready;
        }
        catch (Exception ex) when (IsProviderFailure(ex, ct) || ex is DbException or DbUpdateException)
        {
            logger.LogWarning("No se pudo completar el plan del proyecto {ProjectId}: {ErrorType}", projectId, ex.GetType().Name);
            return State.Pending;
        }
    }

    public async Task<State> PrepareDocumentsAsync(Guid projectId, CancellationToken ct)
    {
        if (!documents.IsConfigured) return State.NotConfigured;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ServiceTimeout);
        try
        {
            await documents.PrepareProjectFolderAsync(projectId, deadline.Token);
            return State.Ready;
        }
        catch (Exception ex) when (IsProviderFailure(ex, ct))
        {
            logger.LogWarning("No se pudo preparar la carpeta del proyecto {ProjectId}: {ErrorType}", projectId, ex.GetType().Name);
            return State.Pending;
        }
    }

    private static bool IsProviderFailure(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is HttpRequestException or JsonException or XmlException
            or InvalidOperationException or OperationCanceledException or IOException or KeyNotFoundException or FormatException;

    public enum State { Ready, NotConfigured, Pending, Closed }
    public sealed record Preparation(State Plan, State Documents);
}
