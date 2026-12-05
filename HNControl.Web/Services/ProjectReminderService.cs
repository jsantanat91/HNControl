using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HNControl.Web.Data;
using HNControl.Web.Models;
using Microsoft.EntityFrameworkCore;
using static HNControl.Web.Services.ClientCommunicationTemplates;

namespace HNControl.Web.Services;

public sealed class ProjectReminderService(ApplicationDbContext db, ProjectHandoverService handovers,
    IEmailSender email, IEventEmailTemplateService templates, ProjectWorkspaceConnections plan, IConfiguration config,
    ILogger<ProjectReminderService> logger)
{
    internal const string Signature = "firma";
    private const string Milestone = "hito";
    private const string PlanMilestone = "hito-plan";
    private const string FirstSignature = "3d";
    private const string SecondSignature = "7d";
    private const int BatchSize = 25;
    private const string Settings = "Projects:Reminders:";

    public async Task RunAsync(DateTime utc, CancellationToken ct)
    {
        var signatures = config.GetValue<bool>(Settings + "SignatureEnabled");
        var milestones = config.GetValue<bool>(Settings + "MilestoneEnabled");
        if (!signatures && !milestones) return;

        utc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        var local = AppTime.ToMx(utc);
        if (local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || local.Hour is < 9 or >= 17) return;
        var today = DateOnly.FromDateTime(local);
        var projects = db.Projects.AsNoTracking().Where(p => p.Status == ProjectStatus.Open && p.Client!.IsActive);
        var configuredProjects = config[Settings + "ProjectIds"];
        if (!string.IsNullOrWhiteSpace(configuredProjects))
        {
            var allowed = configuredProjects.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(value => Guid.TryParse(value, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).Distinct().ToArray();
            if (allowed.Length == 0) return;
            projects = projects.Where(p => allowed.Contains(p.Id));
        }

        if (signatures) await SendSignaturesAsync(projects, today, utc, ct);
        if (milestones && ReadPublicBase() is { } baseUrl) await SendMilestonesAsync(projects, baseUrl, today, utc, ct);
    }

    private async Task SendSignaturesAsync(IQueryable<Project> projects, DateOnly today, DateTime utc, CancellationToken ct)
    {
        var latestInvite = utc.AddDays(-2);
        var earliestInvite = utc.AddDays(-11);
        var dispatches = db.Set<ProjectReminderDispatch>();
        var eligible = db.Set<ProjectHandoverSigner>().AsNoTracking()
            .Where(s => s.SignedAt == null && s.TokenSha256 != null && s.TokenExpiresAt > utc &&
                s.InvitationSentAt >= earliestInvite && s.InvitationSentAt <= latestInvite &&
                s.Handover!.SupersededAt == null && s.Handover.CompletedAt == null && projects.Any(p => p.Id == s.Handover.ProjectId) &&
                (!s.RepresentsProvider || (db.EmployeeProfiles.Any(e => e.UserId == s.Handover.IssuedByUserId && e.IsActive) &&
                    db.Users.Any(u => u.Id == s.Handover.IssuedByUserId && u.Email != null && u.Email.Trim().ToLower() == s.Email))));
        var pending = await eligible
            .OrderBy(s => s.InvitationSentAt).ThenBy(s => s.Id)
            .Select(s => new SignatureCandidate(s.Id, s.Handover!.ProjectId, s.HandoverId, s.Handover.Kind, s.Handover.Number,
                s.Handover.ScopeSha256, s.Handover.Project!.Title, s.Name, s.Email, s.InvitationSentAt!.Value,
                dispatches.Where(d => d.Kind == Signature && d.SubjectId == s.Id && d.Phase == FirstSignature)
                    .Select(d => (DateTime?)d.AttemptedAt).FirstOrDefault(),
                dispatches.Any(d => d.Kind == Signature && d.SubjectId == s.Id && d.Phase == SecondSignature)))
            .ToListAsync(ct);
        var projectScopes = new Dictionary<(Guid, string), string?>();
        var remaining = BatchSize;
        foreach (var signer in pending)
        {
            ct.ThrowIfCancellationRequested();
            var age = today.DayNumber - DateOnly.FromDateTime(AppTime.ToMx(signer.InvitedAt)).DayNumber;
            var phase = age switch
            {
                >= 3 and <= 5 when signer.FirstAttempt == null => FirstSignature,
                >= 7 and <= 10 when !signer.SecondAttempted && (signer.FirstAttempt == null || signer.FirstAttempt <= utc.AddDays(-3)) => SecondSignature,
                _ => null
            };
            if (phase == null || !ProjectStakeholder.IsValidEmail(signer.Email)) continue;
            var key = (signer.ProjectId, signer.ActKind);
            if (!projectScopes.TryGetValue(key, out var scopeSha))
            {
                var project = await projects.SingleOrDefaultAsync(p => p.Id == signer.ProjectId, ct);
                try { scopeSha = project == null ? null : (await handovers.CurrentScopeAsync(project, ct, signer.ActKind)).Sha256; }
                catch (JsonException ex)
                {
                    logger.LogWarning(ex, "No se pudo comprobar el expediente del acta {ActId} del proyecto {ProjectId}.", signer.ActId, signer.ProjectId);
                    scopeSha = null;
                }
                projectScopes[key] = scopeSha;
            }
            if (scopeSha != signer.ScopeSha) continue;

            var title = ProjectHandoverService.Title(signer.ActKind);
            var subject = $"HN Solutions · Firma pendiente · {SingleLine(signer.Project)}";
            var body = Layout("Firma pendiente", $"""
                <p>Hola, <strong>{E(signer.Name)}</strong>.</p>
                <p>Está pendiente tu firma del <strong>{title.ToLowerInvariant()}</strong> del proyecto <strong>{E(signer.Project)}</strong> (revisión {signer.Revision:00}).</p>
                <p>Abre la liga personal en la invitación original para revisar y firmar el acta. Si necesitas que te reenviemos la invitación, comunícate con tu contacto de HN Solutions.</p>
                """, "Gestión de proyectos");
            var rendered = await templates.RenderAsync("projects.signature.reminder", subject, body,
                new Dictionary<string, string>
                {
                    ["Proyecto"] = E(signer.Project), ["Firmante"] = E(signer.Name),
                    ["TipoActa"] = title, ["Revision"] = signer.Revision.ToString("00")
                });
            // Review the invitation immediately before claiming. Re-issuing, signing, or replacing the act cancels this candidate.
            if (!await eligible.AnyAsync(s => s.Id == signer.SignerId && s.HandoverId == signer.ActId &&
                s.InvitationSentAt == signer.InvitedAt, ct)) continue;

            var attempt = new DispatchKey(Signature, signer.SignerId, phase);
            if (!await ClaimAsync(attempt, signer.ProjectId, utc, ct)) continue;
            await SendAsync(signer.ProjectId, signer.Email, rendered, [attempt]);
            if (--remaining == 0) break;
        }
    }

    private async Task SendMilestonesAsync(IQueryable<Project> projects, Uri baseUrl, DateOnly today, DateTime utc, CancellationToken ct)
    {
        var externalEnabled = config.GetValue<bool>(Settings + "OpenProjectMilestones") && plan.CanReadSchedule;
        var schedules = await db.Set<ProjectWorkspace>().AsNoTracking()
            .Where(w => (w.MilestonesJson != "[]" || (externalEnabled && w.OpenProjectId > 0)) && projects.Any(p => p.Id == w.ProjectId) &&
                w.Project!.AssignedEmployee!.IsActive)
            .OrderBy(w => w.ProjectId)
            .Select(w => new MilestoneSchedule(w.ProjectId, w.Project!.Title, w.Project.AssignedEmployee!.FullName ?? "Responsable del proyecto", w.Project.AssignedEmployee.Email,
                db.Users.Where(user => user.Id == w.Project.AssignedUserId).Select(user => user.Email).FirstOrDefault(),
                w.MilestonesJson, w.OpenProjectId)).ToListAsync(ct);
        using var remoteBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        remoteBudget.CancelAfter(TimeSpan.FromMinutes(2));
        var catalog = externalEnabled && schedules.Any(s => s.OpenProjectId > 0) ? await ReadOpenProjectCatalogAsync(remoteBudget.Token, ct) : null;
        var remaining = BatchSize;
        foreach (var schedule in schedules)
        {
            ct.ThrowIfCancellationRequested();
            var recipient = new[] { schedule.Email?.Trim(), schedule.LoginEmail?.Trim() }.FirstOrDefault(ProjectStakeholder.IsValidEmail);
            if (recipient == null) continue;
            var candidates = ReadMilestones(schedule, today);
            if (catalog != null && schedule.OpenProjectId is > 0 and long workspaceId && !remoteBudget.IsCancellationRequested)
            {
                var remote = await ReadOpenProjectMilestonesAsync(schedule, workspaceId, catalog, today, remoteBudget.Token, ct);
                var local = candidates.Select(x => (x.Title.Trim().ToUpperInvariant(), x.Due)).ToHashSet();
                candidates.AddRange(remote.Where(x => !local.Contains((x.Title.Trim().ToUpperInvariant(), x.Due))));
            }
            if (candidates.Count == 0) continue;
            var notified = (await db.Set<ProjectReminderDispatch>().AsNoTracking()
                .Where(d => d.ProjectId == schedule.ProjectId && (d.Kind == Milestone || d.Kind == PlanMilestone))
                .Select(d => new DispatchKey(d.Kind, d.SubjectId, d.Phase)).ToListAsync(ct)).ToHashSet();
            var pending = candidates.Where(c => !notified.Contains(c.Key))
                .OrderBy(c => c.Key.Kind, StringComparer.Ordinal).ThenBy(c => c.Key.SubjectId).ThenBy(c => c.Key.Phase, StringComparer.Ordinal).ToList();
            if (pending.Count == 0) continue;

            // Avoid dispatch to a former owner, or after this list changed while the reminder batch was running.
            if (!await db.Set<ProjectWorkspace>().AnyAsync(w => w.ProjectId == schedule.ProjectId && w.MilestonesJson == schedule.MilestonesJson &&
                w.OpenProjectId == schedule.OpenProjectId &&
                projects.Any(p => p.Id == w.ProjectId) && w.Project!.AssignedEmployee!.IsActive &&
                w.Project.AssignedEmployee.Email == schedule.Email &&
                db.Users.Where(u => u.Id == w.Project.AssignedUserId).Select(u => u.Email).FirstOrDefault() == schedule.LoginEmail, ct)) continue;
            var admitted = new List<MilestoneCandidate>();
            (string Subject, string Body) rendered;
            await using (var transaction = await db.Database.BeginTransactionAsync(ct))
            {
                foreach (var entry in pending)
                {
                    if (await ClaimAsync(entry.Key, schedule.ProjectId, utc, ct)) admitted.Add(entry);
                }
                if (admitted.Count == 0) continue;
                rendered = await RenderMilestonesAsync(schedule, admitted, baseUrl);
                await transaction.CommitAsync(ct);
            }
            await SendAsync(schedule.ProjectId, recipient, rendered, admitted.Select(x => x.Key).ToList());
            if (--remaining == 0) break;
        }
    }

    private List<MilestoneCandidate> ReadMilestones(MilestoneSchedule schedule, DateOnly today)
    {
        List<ProjectMilestone>? rows;
        try { rows = JsonSerializer.Deserialize<List<ProjectMilestone>>(schedule.MilestonesJson); }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "No se pudieron leer los hitos del proyecto {ProjectId}.", schedule.ProjectId);
            return [];
        }

        return (rows ?? []).Where(m => m != null && m.Id != Guid.Empty && !m.Done && !string.IsNullOrWhiteSpace(m.Title))
            .Where(m => m.End >= today.AddDays(-14) && m.End <= today.AddDays(3))
            .Select(m => BuildMilestone(Milestone, m.Id, m.Title, m.End, today)).DistinctBy(x => x.Key).ToList();
    }

    private async Task<ProjectWorkspaceConnections.ReminderCatalog?> ReadOpenProjectCatalogAsync(CancellationToken budget, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(budget);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try { return await plan.GetReminderCatalogAsync(deadline.Token); }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            logger.LogWarning(ex, "No se pudo comprobar el catálogo de hitos de OpenProject.");
            return null;
        }
    }

    private async Task<IReadOnlyList<MilestoneCandidate>> ReadOpenProjectMilestonesAsync(MilestoneSchedule schedule, long workspaceId,
        ProjectWorkspaceConnections.ReminderCatalog catalog, DateOnly today, CancellationToken budget, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(budget);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            var rows = await plan.GetOpenMilestonesAsync(workspaceId, catalog, today.AddDays(-14), today.AddDays(3), deadline.Token);
            return rows.Select(row => BuildMilestone(PlanMilestone, RemoteMilestoneId(schedule.ProjectId, workspaceId, row.Id),
                row.Title, row.Date, today, row.Id)).ToList();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            logger.LogWarning(ex, "No se pudieron comprobar los hitos de OpenProject para {ProjectId}.", schedule.ProjectId);
            return [];
        }
    }

    private static Guid RemoteMilestoneId(Guid project, long workspace, long id)
    {
        var key = FormattableString.Invariant($"{project:N}/{workspace}/{id}");
        return new Guid(SHA256.HashData(Encoding.ASCII.GetBytes(key)).AsSpan(0, 16));
    }

    private static MilestoneCandidate BuildMilestone(string kind, Guid id, string title, DateOnly due, DateOnly today, long? packageId = null) =>
        new(new(kind, id, $"{(due < today ? "v" : "p")}-{due:yyyyMMdd}"), title, due, due < today, packageId);

    private Task<(string Subject, string Body)> RenderMilestonesAsync(MilestoneSchedule schedule, List<MilestoneCandidate> milestones, Uri baseUrl)
    {
        var remoteOnly = milestones.All(m => m.PackageId.HasValue);
        var link = new Uri(baseUrl, remoteOnly
            ? $"Projects/Plan/{schedule.ProjectId:D}"
            : $"Projects/Workspace/{schedule.ProjectId:D}#cronograma").AbsoluteUri;
        var list = string.Join("", milestones.OrderBy(m => m.Due).Select(c => $"""
            <li>{MilestoneLink(c, schedule.ProjectId, baseUrl)} · {c.Due:dd/MM/yyyy} · {(c.Overdue ? "Vencido" : "Próximo a vencer")}</li>
            """));
        var subject = $"HN Control · Hitos pendientes · {SingleLine(schedule.Project)}";
        var body = Layout("Hitos pendientes del proyecto", $"""
            <p>Hola, <strong>{E(schedule.Owner)}</strong>.</p>
            <p>Revisa los hitos pendientes de <strong>{E(schedule.Project)}</strong>.</p>
            <ul>{list}</ul>
            <p><a href="{E(link)}" style="display:inline-block;background:#086db4;color:#fff;padding:10px 16px;border-radius:5px">{(remoteOnly ? "Ver plan de trabajo" : "Ver hitos en HN Control")}</a></p>
            """, "Gestión de proyectos");
        return templates.RenderAsync("projects.milestones.reminder", subject, body, new Dictionary<string, string>
        {
            ["Proyecto"] = E(schedule.Project), ["Responsable"] = E(schedule.Owner), ["Hitos"] = list, ["Liga"] = E(link)
        });
    }

    private static string MilestoneLink(MilestoneCandidate item, Guid projectId, Uri baseUrl) =>
        item.PackageId is long package ? $"<a href=\"{E(new Uri(baseUrl, $"Projects/Plan/{projectId:D}?packageId={package}#paquete").AbsoluteUri)}\">{E(item.Title)}</a>"
            : $"<strong>{E(item.Title)}</strong>";

    private async Task<bool> ClaimAsync(DispatchKey key, Guid projectId, DateTime utc, CancellationToken ct)
    {
        // An SMTP disconnect may occur after the message was accepted. Persist the slot before sending,
        // so a restart or another worker cannot repeat the same notification with an uncertain result.
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ProjectReminderDispatches" ("Kind", "SubjectId", "Phase", "ProjectId", "AttemptedAt")
            VALUES ({key.Kind}, {key.SubjectId}, {key.Phase}, {projectId}, {utc})
            ON CONFLICT ("Kind", "SubjectId", "Phase") DO NOTHING
            """, ct) == 1;
    }

    private async Task SendAsync(Guid projectId, string recipient, (string Subject, string Body) message, IReadOnlyCollection<DispatchKey> claims)
    {
        try
        {
            await email.SendAsync(recipient, SingleLine(message.Subject), message.Body);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            foreach (var claim in claims)
            {
                await db.Set<ProjectReminderDispatch>()
                    .Where(d => d.Kind == claim.Kind && d.SubjectId == claim.SubjectId && d.Phase == claim.Phase)
                    .ExecuteUpdateAsync(up => up.SetProperty(d => d.SentAt, DateTime.UtcNow), deadline.Token);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Resultado SMTP sin confirmar para recordatorio de proyecto {ProjectId} ({Kind}).", projectId, claims.First().Kind);
        }
    }

    private Uri? ReadPublicBase()
    {
        var value = config["PublicLinks:BaseUrl"]?.Trim().TrimEnd('/');
        if (!string.IsNullOrWhiteSpace(value) && Uri.TryCreate(value + "/", UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0)
            return uri;
        logger.LogWarning("Los avisos de hitos requieren PublicLinks:BaseUrl con una URL HTTPS de HN Control.");
        return null;
    }

    private static string SingleLine(string value) => string.Join(" ", value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
    private sealed record SignatureCandidate(Guid SignerId, Guid ProjectId, Guid ActId, string ActKind, int Revision, string ScopeSha,
        string Project, string Name, string Email, DateTime InvitedAt, DateTime? FirstAttempt, bool SecondAttempted);
    private sealed record MilestoneSchedule(Guid ProjectId, string Project, string Owner, string? Email, string? LoginEmail, string MilestonesJson, long? OpenProjectId);
    private sealed record MilestoneCandidate(DispatchKey Key, string Title, DateOnly Due, bool Overdue, long? PackageId);
    private sealed record DispatchKey(string Kind, Guid SubjectId, string Phase);
}
