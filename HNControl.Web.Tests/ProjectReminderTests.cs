using System.Security.Cryptography;
using System.Net;
using System.Text;
using System.Text.Json;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

internal static class ProjectReminderTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var ct = CancellationToken.None;
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        var monday = new DateTime(2026, 12, 7, 15, 30, 0, DateTimeKind.Utc);
        var mondayCdmx = DateOnly.FromDateTime(AppTime.ToMx(monday));
        var sender = new FakeEmail();
        var handovers = new ProjectHandoverService(db, sender);
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PublicLinks:BaseUrl"] = "https://control.example.test/control",
            ["Projects:OpenProject:BaseUrl"] = "https://plan.example.test",
            ["Projects:OpenProject:ApiKey"] = "clave-api-ficticia"
        }).Build();
        using var remote = new FakePlan();
        var plan = new ProjectWorkspaceConnections(new PlanFactory(remote), cfg);
        ProjectReminderService NewService() => new(db, handovers, sender, new EventEmailTemplateService(db), plan, cfg, NullLogger<ProjectReminderService>.Instance);

        var ownerIdentity = new ApplicationUser { Id = "coordinacion", UserName = "ingenieria@example.test", Email = "ingenieria@example.test" };
        var owner = new EmployeeProfile { UserId = ownerIdentity.Id, FullName = "María Herrera", IsActive = true };
        var client = new Client { Name = "Cliente de prueba", IsActive = true };
        var project = new Project { Title = "Entrega <Centro>", Objective = "Conectar sede", Scope = "Instalación de enlace", Client = client, AssignedEmployee = owner };
        var near = new ProjectMilestone(Guid.NewGuid(), "Prueba de recepción", "", mondayCdmx, mondayCdmx.AddDays(2), false);
        var overdue = new ProjectMilestone(Guid.NewGuid(), "Validación anterior", "", mondayCdmx.AddDays(-3), mondayCdmx.AddDays(-1), false);
        var completed = overdue with { Id = Guid.NewGuid(), Title = "Hito terminado", Done = true };
        var old = overdue with { Id = Guid.NewGuid(), Title = "Fuera de ventana", End = mondayCdmx.AddDays(-40) };
        var workspace = new ProjectWorkspace
        {
            Project = project, ProjectId = project.Id, Charter = "Validar instalación antes de operar",
            MilestonesJson = JsonSerializer.Serialize(new[] { near, overdue, completed, old }),
            StakeholdersJson = JsonSerializer.Serialize(new[]
            {
                new ProjectStakeholder(Guid.NewGuid(), "Ana <Cliente>", "Cliente", "ana@example.test"),
                new ProjectStakeholder(Guid.NewGuid(), "Firma anterior", "Cliente", "expired@example.test"),
                new ProjectStakeholder(Guid.NewGuid(), "Firma sin invitación", "Cliente", "unknown@example.test")
            })
        };
        db.AddRange(ownerIdentity, project, workspace);
        await db.SaveChangesAsync(ct);
        var scope = await handovers.CurrentScopeAsync(project, ct, ProjectHandoverService.Charter);
        var actId = await handovers.IssueAsync(project.Id, ownerIdentity.Id, scope.Sha256, ct, ProjectHandoverService.Charter);
        var actSigners = await db.Set<ProjectHandoverSigner>().Where(s => s.HandoverId == actId).ToListAsync(ct);
        var personalToken = new string('c', 64);
        var active = actSigners.Single(s => s.Email == "ana@example.test");
        active.TokenSha256 = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(personalToken)));
        active.TokenExpiresAt = monday.AddDays(30);
        active.InvitationSentAt = monday.AddDays(-4);
        var expired = actSigners.Single(s => s.Email == "expired@example.test");
        expired.TokenSha256 = new string('F', 64);
        expired.InvitationSentAt = monday.AddDays(-4);
        expired.TokenExpiresAt = monday.AddDays(-1);
        actSigners.Single(s => s.RepresentsProvider).SignedAt = monday.AddDays(-1);
        await db.SaveChangesAsync(ct);

        await NewService().RunAsync(monday, ct);
        check(sender.Attempts.Count == 0, "Recordatorios desactivados al desplegar por omisión");
        cfg["Projects:Reminders:SignatureEnabled"] = "true";
        cfg["Projects:Reminders:MilestoneEnabled"] = "true";
        await NewService().RunAsync(monday.AddDays(-2), ct);
        await NewService().RunAsync(monday.AddHours(-1), ct);
        check(sender.Attempts.Count == 0, "Respeta días hábiles y horario de Ciudad de México");
        cfg["Projects:Reminders:ProjectIds"] = Guid.NewGuid().ToString("D");
        await NewService().RunAsync(monday, ct);
        check(sender.Attempts.Count == 0, "Sólo opera en los proyectos de la lista permitida cuando está configurada");
        cfg["Projects:Reminders:ProjectIds"] = project.Id.ToString("D");
        sender.FailFor = active.Email;
        sender.VerifyClaim = async to => check(await db.Set<ProjectReminderDispatch>().CountAsync(d =>
            d.ProjectId == project.Id && d.Kind == (to == active.Email ? "firma" : "hito"), ct) > 0, "La reserva queda persistida antes de llamar SMTP");
        await NewService().RunAsync(monday, ct);
        var signatureReminder = sender.Attempts.Single(x => x.To == active.Email);
        var milestoneReminder = sender.Attempts.Single(x => x.To == ownerIdentity.Email);
        var milestoneText = WebUtility.HtmlDecode(milestoneReminder.Body);
        check(signatureReminder.Body.Contains("invitación original", StringComparison.Ordinal) &&
            signatureReminder.Body.Contains("Ana &lt;Cliente&gt;", StringComparison.Ordinal) &&
            !signatureReminder.Body.Contains(personalToken, StringComparison.Ordinal) && sender.Attempts.Count == 2,
            "Avisa sólo a firmante pendiente con liga vigente y conserva privada la liga original");
        check((await handovers.ReadPublicAsync(personalToken, ct))?.Id == actId && active.InvitationSentAt == monday.AddDays(-4),
            "Recordatorio conserva exactamente la liga e invitación original");
        check(milestoneText.Contains("Prueba de recepción", StringComparison.Ordinal) &&
            milestoneText.Contains("Validación anterior", StringComparison.Ordinal) &&
            !milestoneText.Contains("Hito terminado", StringComparison.Ordinal) &&
            !milestoneText.Contains("Fuera de ventana", StringComparison.Ordinal) &&
            milestoneReminder.Body.Contains("https://control.example.test/control/Projects/Workspace/", StringComparison.Ordinal),
            "Agrupa próximos y vencidos para el responsable interno y conserva el prefijo de la aplicación");
        check(await db.Set<ProjectReminderDispatch>().CountAsync(d => d.SentAt != null, ct) == 2 &&
            await db.Set<ProjectReminderDispatch>().CountAsync(d => d.SentAt == null, ct) == 1, "Separa envío confirmado de resultado SMTP incierto");

        sender.FailFor = null;
        await NewService().RunAsync(monday.AddMinutes(30), ct);
        check(sender.Attempts.Count == 2, "Nuevos ciclos no repiten hitos ni intentos SMTP inciertos en la misma fase");
        var charter = workspace.Charter;
        workspace.Charter += " ajuste";
        await db.SaveChangesAsync(ct);
        await NewService().RunAsync(monday.AddDays(4), ct);
        check(sender.Attempts.Count(x => x.To == active.Email) == 1, "Un acta con alcance desactualizado no genera recordatorio");
        workspace.Charter = charter;
        await db.SaveChangesAsync(ct);
        await NewService().RunAsync(monday.AddDays(4).AddMinutes(30), ct);
        check(sender.Attempts.Count(x => x.To == active.Email) == 2 &&
            (await handovers.ListAsync(project.Id, ct, ProjectHandoverService.Charter)).Single().Signers.Single(s => s.Id == active.Id).ReminderSent.HasValue,
            "Envía el segundo recordatorio y muestra el último envío en el expediente");
        check(sender.Attempts.Count(x => x.To == ownerIdentity.Email) == 2 && sender.Attempts.Last(x => x.To == ownerIdentity.Email).Body.Contains("Vencido", StringComparison.Ordinal),
            "Un hito próximo puede generar un aviso nuevo cuando vence, una sola vez por fase");
        project.Status = ProjectStatus.Closed;
        workspace.MilestonesJson = JsonSerializer.Serialize(new[] { near with { Id = Guid.NewGuid(), End = mondayCdmx.AddDays(5) } });
        await db.SaveChangesAsync(ct);
        await NewService().RunAsync(monday.AddDays(4).AddHours(1), ct);
        check(sender.Attempts.Count == 4, "Proyectos cerrados quedan fuera de los avisos");
        project.Status = ProjectStatus.Open;
        workspace.MilestonesJson = "[]";
        workspace.OpenProjectId = 72;
        await db.SaveChangesAsync(ct);
        await NewService().RunAsync(monday.AddDays(4).AddHours(1), ct);
        check(remote.Calls == 0, "Los hitos remotos se consultan sólo con el ajuste adicional habilitado");
        cfg["Projects:Reminders:OpenProjectMilestones"] = "true";
        await NewService().RunAsync(monday.AddDays(4).AddHours(1), ct);
        var planNotice = sender.Attempts.Last();
        check(remote.Calls == 3 && sender.Attempts.Count == 5 && planNotice.To == ownerIdentity.Email &&
            WebUtility.HtmlDecode(planNotice.Body).Contains("Hito válido del plan", StringComparison.Ordinal) && planNotice.Body.Contains("packageId=184#paquete", StringComparison.Ordinal) &&
            !planNotice.Body.Contains("No incluir", StringComparison.Ordinal),
            "Sólo avisa hitos remotos con estado abierto comprobado y pertenecientes al plan");
        await NewService().RunAsync(monday.AddDays(4).AddHours(2), ct);
        check(sender.Attempts.Count == 5, "Identificador persistente deduplica el hito de OpenProject");
        remote.FailWorkspace = true;
        workspace.MilestonesJson = JsonSerializer.Serialize(new[] { near with { Id = Guid.NewGuid(), End = mondayCdmx.AddDays(5) } });
        await db.SaveChangesAsync(ct);
        await NewService().RunAsync(monday.AddDays(4).AddHours(3), ct);
        check(sender.Attempts.Count == 6 && WebUtility.HtmlDecode(sender.Attempts.Last().Body).Contains(near.Title, StringComparison.Ordinal),
            "Una consulta remota interrumpida no bloquea los avisos de hitos locales");
        owner.IsActive = false;
        var inactiveSigner = actSigners.Single(s => s.RepresentsProvider);
        inactiveSigner.SignedAt = null;
        inactiveSigner.InvitationSentAt = monday;
        inactiveSigner.TokenExpiresAt = monday.AddDays(40);
        inactiveSigner.TokenSha256 = new string('D', 64);
        await db.SaveChangesAsync(ct);
        await NewService().RunAsync(monday.AddDays(4).AddHours(4), ct);
        check(sender.Attempts.Count == 6, "Un representante interno que causó baja queda fuera de los correos automáticos");
    }

    private sealed class FakeEmail : IEmailSender
    {
        public List<(string To, string Subject, string Body)> Attempts { get; } = [];
        public string? FailFor { get; set; }
        public Func<string, Task>? VerifyClaim { get; set; }

        public async Task SendAsync(string toEmail, string subject, string htmlBody, byte[]? attachmentBytes = null,
            string? attachmentName = null, string? attachmentContentType = null, IReadOnlyCollection<string>? ccEmails = null)
        {
            Attempts.Add((toEmail, subject, htmlBody));
            if (VerifyClaim != null) await VerifyClaim(toEmail);
            if (toEmail == FailFor) throw new IOException("SMTP simulado desconectado");
        }
    }

    private sealed class PlanFactory(FakePlan handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class FakePlan : HttpMessageHandler
    {
        public int Calls;
        public bool FailWorkspace;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var path = request.RequestUri!.AbsolutePath;
            if (FailWorkspace && path == "/api/v3/workspaces/72/work_packages") throw new TaskCanceledException();
            var json = path switch
            {
                "/api/v3/statuses" => """{"_embedded":{"elements":[{"id":5,"isClosed":false},{"id":6,"isClosed":true}]}}""",
                "/api/v3/types" => """{"_embedded":{"elements":[{"id":8,"isMilestone":false},{"id":9,"isMilestone":true}]}}""",
                "/api/v3/workspaces/72/work_packages" => """
                    {"total":4,"_embedded":{"elements":[
                    {"id":184,"subject":"Hito válido del plan","date":"2026-12-12","_links":{"status":{"href":"/api/v3/statuses/5"},"type":{"href":"/api/v3/types/9"},"project":{"href":"/api/v3/workspaces/72"}}},
                    {"id":185,"subject":"No incluir cerrado","date":"2026-12-12","_links":{"status":{"href":"/api/v3/statuses/6"},"type":{"href":"/api/v3/types/9"},"project":{"href":"/api/v3/workspaces/72"}}},
                    {"id":186,"subject":"No incluir genérico","date":"2026-12-12","_links":{"status":{"href":"/api/v3/statuses/5"},"type":{"href":"/api/v3/types/8"},"project":{"href":"/api/v3/workspaces/72"}}},
                    {"id":187,"subject":"No incluir otro plan","date":"2026-12-12","_links":{"status":{"href":"/api/v3/statuses/5"},"type":{"href":"/api/v3/types/9"},"project":{"href":"/api/v3/workspaces/70"}}}
                    ]}}
                    """,
                _ => throw new InvalidOperationException($"Ruta imprevista de prueba: {path}")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/hal+json") });
        }
    }
}
