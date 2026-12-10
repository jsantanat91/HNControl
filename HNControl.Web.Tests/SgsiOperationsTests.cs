using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Pages.SecurityManagement;
using HNControl.Web.Services;
using HNControl.Web.Services.InternalDocuments;
using HNControl.Web.Services.SecurityManagement;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using static HNControl.Web.Services.SecurityManagement.SgsiOperationResultCode;

internal static class SgsiOperationsTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var ct = CancellationToken.None;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        var owner = new EmployeeProfile { UserId = "owner", FullName = "Responsable de prueba", IsActive = true, EmployeeNumber = "HN-OPS-001" };
        var client = new Client { Name = "Cliente de prueba", ClientCode = "HN-OPS-01" };
        var other = new Client { Name = "Otro cliente", ClientCode = "HN-OPS-02" };
        var evidence = new InternalDocumentRevision
        {
            Id = Guid.NewGuid(), Number = 1, Title = "Evidencia de pruebas NOC", PublishedAt = DateTime.UtcNow,
            State = InternalDocumentState.Published,
            Document = new InternalDocument { Id = Guid.NewGuid(), Library = InternalDocumentLibrary.Noc, RevisionNumber = 1, PublishedRevisionNumber = 1 }
        };
        db.AddRange(owner, client, other, evidence);
        await db.SaveChangesAsync(ct);

        using var handler = new FoliosFixture(client.Id);
        using var http = new HttpClient(handler, disposeHandler: false);
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SupportTickets:ApiKey"] = "integration-fixture-for-sgsi-operations-checks"
        }).Build();
        var support = new SupportTicketsApi(http, settings);
        var authorization = new FixtureActions();
        var documents = new InternalDocumentWorkflow(db, new InternalDocumentAccess(authorization), null!);
        var workflow = new SgsiOperationsService(db, authorization, support, documents);
        var editor = User("editor");
        var incidentEditor = User("incident-editor");
        var reviewer = User("reviewer");
        var reviewerNoc = User("reviewer-noc");

        SgsiOperationInput New(SgsiOperationKind kind) => new()
        {
            Kind = kind, Title = "Expediente de prueba", Description = "Descripción de la evaluación", OwnerId = owner.UserId,
            DueOn = DateOnly.FromDateTime(AppTime.Today.AddDays(3)), Details = new() { EventOn = DateOnly.FromDateTime(AppTime.Today) }
        };
        Task<SgsiOperationResult> Create(Guid key, SgsiOperationInput input, ClaimsPrincipal user) => workflow.SaveAsync(null, key, 0, input, user, ct);
        Task<SgsiOperationResult> Change(Guid id, int rev, string step, ClaimsPrincipal user, SgsiOperationOutcome? outcome = null) =>
            workflow.TransitionAsync(id, rev, step, step == "submit" ? null : "Revisión de prueba", outcome, user, ct);
        OperationsModel Page(ClaimsPrincipal user) => new(db, workflow, documents, support)
        {
            PageContext = new PageContext { HttpContext = new DefaultHttpContext { User = user } }
        };

        var incident = New(SgsiOperationKind.Incident);
        incident.ClientId = client.Id;
        incident.SupportTicketId = 9;
        incident.Details.Severity = "Alta";
        incident.Details.Impact = "Impacto verificado";
        incident.Details.Containment = "Contención verificada";
        check((await Create(Guid.NewGuid(), incident, editor)).Code == Forbidden
            && await Page(editor).OnGetSupportFoliosAsync(client.Id, 1, ct) is ForbidResult && handler.Calls.Count == 0,
            "SGSI: el permiso de incidentes protege el expediente y los folios");

        var incidentId = Guid.NewGuid();
        var incidentPage = Page(incidentEditor);
        var folios = await incidentPage.OnGetSupportFoliosAsync(client.Id, 1, ct) as JsonResult;
        var response = JsonSerializer.Serialize(folios?.Value);
        check(response.Contains("HN-0009") && !response.Contains(FoliosFixture.ExternalSubject) && !response.Contains("CustomerEmail"),
            "SGSI: el selector de Support expone sólo el identificador y el folio");
        incident.ClientId = other.Id;
        check((await Create(incidentId, incident, incidentEditor)).Code == Invalid, "SGSI: se rechaza un folio de otra empresa");
        incident.ClientId = client.Id;
        check((await Create(incidentId, incident, incidentEditor)).Code == Saved && (await Create(incidentId, incident, incidentEditor)).Code == Saved,
            "SGSI: reintentar el alta conserva el expediente idempotente");
        var captured = await db.Set<SgsiOperation>().AsNoTracking().SingleAsync(x => x.Id == incidentId, ct);
        check(captured.SupportFolio == "HN-0009" && captured.SupportTicketId == 9 && !captured.DetailsJson.Contains(FoliosFixture.ExternalSubject)
            && handler.Calls.All(x => x.EndsWith("/tickets", StringComparison.Ordinal))
            && await db.Set<SgsiOperationEvent>().CountAsync(x => x.OperationId == incidentId, ct) == 1,
            "SGSI: consulta por cliente, folio comprobado y sin extracción de conversaciones");

        var corrective = New(SgsiOperationKind.CorrectiveAction);
        corrective.RelatedOperationId = incidentId;
        corrective.Details.Findings = "Causa raíz";
        corrective.Details.ActionPlan = "Corregir causa";
        var correctiveId = Guid.NewGuid();
        check((await Create(correctiveId, corrective, editor)).Code == Invalid
            && (await Create(correctiveId, corrective, incidentEditor)).Code == Saved,
            "SGSI: una acción correctiva por incidente requiere acceso al expediente de origen");
        var editorAccess = await workflow.AccessAsync(editor);
        check(!await workflow.Visible(editorAccess).AnyAsync(x => x.Id == incidentId || x.Id == correctiveId, ct)
            && (await Change(incidentId, 1, "close", reviewer, SgsiOperationOutcome.Completed)).Code == NotFound
            && (await workflow.SaveAsync(correctiveId, Guid.Empty, 1, corrective, editor, ct)).Code == NotFound,
            "SGSI: la búsqueda, edición y cierre protegen incidentes y correcciones vinculadas");
        corrective.RelatedOperationId = null;
        check((await workflow.SaveAsync(correctiveId, Guid.Empty, 1, corrective, incidentEditor, ct)).Code == Invalid,
            "SGSI: el vínculo de una corrección conserva la confidencialidad del expediente de origen");

        var change = New(SgsiOperationKind.ProductionChange);
        var changeId = Guid.NewGuid();
        check((await Create(changeId, change, editor)).Code == Saved && (await Change(changeId, 1, "submit", editor)).Code == Invalid,
            "SGSI: un cambio requiere versión, commit, pruebas y reversión antes de enviarse");
        change.Details.Release = "1.2.3";
        change.Details.Commit = "a1b2c3d";
        change.Details.Tests = "Pruebas aprobadas";
        change.Details.Rollback = "Volver a la imagen firmada previa";
        change.EvidenceRevisionId = evidence.Id;
        check((await workflow.SaveAsync(changeId, Guid.Empty, 1, change, editor, ct)).Code == Invalid
            && (await workflow.SaveAsync(changeId, Guid.Empty, 1, change, incidentEditor, ct)).Code == Saved,
            "SGSI: capturar evidencia exige permiso de lectura de la biblioteca");
        change.EvidenceRevisionId = null;
        check((await workflow.SaveAsync(changeId, Guid.Empty, 1, change, editor, ct)).Code == Conflict
            && (await workflow.SaveAsync(changeId, Guid.Empty, 2, change, editor, ct)).Code == Saved
            && (await db.Set<SgsiOperation>().AsNoTracking().SingleAsync(x => x.Id == changeId, ct)).EvidenceRevisionId == evidence.Id,
            "SGSI: evita edición obsoleta y conserva evidencia cuando la biblioteca está protegida");
        check((await Change(changeId, 3, "submit", editor)).Code == Saved
            && (await Change(changeId, 4, "approve", editor)).Code == Forbidden
            && (await Change(changeId, 4, "close", reviewerNoc, SgsiOperationOutcome.Completed)).Code == Invalid
            && (await Change(changeId, 4, "approve", reviewer)).Code == Invalid,
            "SGSI: la aprobación requiere permiso, acceso a la evidencia y precede al cierre de producción");
        check((await Change(changeId, 4, "approve", reviewerNoc)).Code == Saved
            && (await Change(changeId, 5, "close", reviewerNoc, SgsiOperationOutcome.Reverted)).Code == Saved,
            "SGSI: registra aprobación y resultado de reversión");
        var timeline = await db.Set<SgsiOperationEvent>().Where(x => x.OperationId == changeId).OrderBy(x => x.Revision).ToListAsync(ct);
        check(timeline.Select(x => x.Action).SequenceEqual(["created", "updated", "updated", "submit", "approve", "close"])
            && timeline.Last().ActorId == "reviewer-noc", "SGSI: el historial conserva cada decisión con su autor y versión");

        var drill = New(SgsiOperationKind.Continuity);
        drill.Details.RpoTarget = 0;
        drill.Details.RpoActual = 0;
        drill.Details.RtoTarget = 20;
        drill.Details.Findings = "Recuperación medida";
        var drillId = Guid.NewGuid();
        check((await Create(drillId, drill, editor)).Code == Saved && (await Change(drillId, 1, "submit", editor)).Code == Invalid,
            "SGSI: distingue una medición cero de una medición sin captura");
        drill.Details.RtoActual = 10;
        check((await workflow.SaveAsync(drillId, Guid.Empty, 1, drill, editor, ct)).Code == Saved
            && (await Change(drillId, 2, "submit", editor)).Code == Saved
            && (await Change(drillId, 3, "close", reviewer, SgsiOperationOutcome.Completed)).Code == Saved,
            "SGSI: ejercicio de continuidad con objetivos y mediciones completas llega al cierre");

        var offboard = New(SgsiOperationKind.AccessReview);
        offboard.Details.AccessMode = SgsiAccessReviewMode.Offboarding;
        offboard.Details.AccessSubject = "Persona de prueba";
        offboard.Details.Findings = "Se verificó el acceso en cada servicio";
        offboard.Details.ControlAccess = offboard.Details.SupportAccess = offboard.Details.OpenProjectAccess = SgsiAccessCheck.Revoked;
        offboard.Details.NextcloudAccess = SgsiAccessCheck.NotApplicable;
        var reviewId = Guid.NewGuid();
        check((await Create(reviewId, offboard, editor)).Code == Saved && (await Change(reviewId, 1, "submit", editor)).Code == Invalid,
            "SGSI: la baja no avanza con sesiones o tokens sin verificar");
        offboard.Details.TokenAccess = SgsiAccessCheck.Revoked;
        check((await workflow.SaveAsync(reviewId, Guid.Empty, 1, offboard, editor, ct)).Code == Saved
            && (await Change(reviewId, 2, "submit", editor)).Code == Saved,
            "SGSI: la baja avanza al completar la verificación de plataformas y tokens");
    }

    private static ClaimsPrincipal User(string id) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, id), new Claim(ClaimTypes.Name, id), new Claim(ClaimTypes.Role, AppRoles.Employee)], "fixture"));

    private sealed class FixtureActions : IActionAccessService
    {
        public Task<HashSet<string>> GetAllowedActionsAsync(ClaimsPrincipal user)
        {
            var keys = new HashSet<string> { AppActions.SecurityManagementView };
            switch (user.Identity?.Name)
            {
                case "incident-editor":
                    keys.Add(AppActions.SecurityManagementIncidents);
                    keys.Add(InternalDocumentAccess.Permission(InternalDocumentLibrary.Noc, "View"));
                    goto case "editor";
                case "editor":
                    keys.Add(AppActions.SecurityManagementEdit);
                    break;
                case "reviewer-noc":
                    keys.Add(InternalDocumentAccess.Permission(InternalDocumentLibrary.Noc, "View"));
                    goto case "reviewer";
                case "reviewer":
                    keys.Add(AppActions.SecurityManagementApprove);
                    break;
            }
            return Task.FromResult(keys);
        }

        public async Task<bool> HasActionAsync(ClaimsPrincipal user, string actionKey) => (await GetAllowedActionsAsync(user)).Contains(actionKey);
    }

    private sealed class FoliosFixture(Guid client) : HttpMessageHandler
    {
        public const string ExternalSubject = "Asunto externo de prueba que se mantiene en Support";
        public List<string> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add(path);
            if (request.Method != HttpMethod.Get || !path.EndsWith("/tickets", StringComparison.Ordinal))
                throw new InvalidOperationException("SGSI only requests ticket lists in this fixture.");
            var tickets = path.Contains(client.ToString(), StringComparison.Ordinal)
                ? new[] { new SupportTicketsApi.Ticket(9, "HN-0009", ExternalSubject, "Incidencia", "OPEN", "HIGH", null, null,
                    null, null, null, "Contacto externo", "externo@example.test") }
                : [];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new SupportTicketsApi.TicketList(tickets, new(1, 12, tickets.Length, 1)))
            });
        }
    }
}
