using System.Net;
using System.Security.Claims;
using System.Text.Json;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Pages.Projects;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

internal static class ProjectWorkspaceTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var fixtures = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Projects:OpenProject:BaseUrl"] = "https://planning.example.test/openproject",
            ["Projects:OpenProject:ApiKey"] = "test-api-key",
            ["Projects:Nextcloud:BaseUrl"] = "https://files.example.test/cloud"
        }).Build();
        var handler = new OpenProjectFixture();
        var connections = new ProjectWorkspaceConnections(new ScheduleFactory(handler), fixtures);
        var schedule = await connections.GetScheduleAsync(42, CancellationToken.None);
        check(handler.Path == "/openproject/api/v3/workspaces/42/work_packages?pageSize=50&filters=%5B%5D"
            && handler.Token == "Bearer test-api-key" && schedule.Items.Single().Subject == "Integrar enlace",
            "Project Workspace reads linked OpenProject schedule using its scoped key");
        check(connections.DocumentsLink(78)?.AbsoluteUri == "https://files.example.test/cloud/index.php/f/78",
            "Project Workspace opens a Nextcloud file ID on the configured server");
        fixtures["Projects:Nextcloud:BaseUrl"] = "javascript:alert(1)";
        check(connections.DocumentsLink(78) is null, "Project Workspace rejects invalid integration URL schemes");
        fixtures["Projects:OpenProject:BaseUrl"] = "https://planning.example.test";
        fixtures["Projects:OpenProject:ApiBaseUrl"] = "http://hn-project-tools-openproject:8080";
        await connections.GetScheduleAsync(42, CancellationToken.None);
        check(handler.ApiAuthority == "hn-project-tools-openproject:8080" && handler.Host == "planning.example.test"
            && handler.ForwardedProto == "https",
            "Project Workspace uses only the named Docker upstream while preserving the canonical scheme and host");
        fixtures["Projects:OpenProject:ApiBaseUrl"] = "http://planning.example.test:8080";
        check(!connections.CanReadSchedule, "Project Workspace rejects custom plaintext API hosts");
        fixtures["Projects:OpenProject:ApiBaseUrl"] = null;
        await RunPlanAsync(fixtures, check);

        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var customer = new Client { Name = "Cliente de prueba", IsActive = true };
        var project = new Project
        {
            Client = customer,
            AssignedEmployee = new EmployeeProfile { UserId = "owner", FullName = "Responsable" },
            AssignedUserId = "owner",
            Title = "Acceso de prueba"
        };
        db.Projects.Add(project);
        await db.SaveChangesAsync();

        WorkspaceModel NewPage(string role, string user = "manager", IHttpClientFactory? docsFactory = null)
        {
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.Role, role), new Claim(ClaimTypes.NameIdentifier, user), new Claim(ClaimTypes.Name, user)],
                "test");
            var http = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
            return new WorkspaceModel(db, new Actions(), connections, new NextcloudProjectDocuments(docsFactory ?? new ScheduleFactory(handler), fixtures))
            {
                PageContext = new PageContext { HttpContext = http },
                TempData = new TempDataDictionary(http, new ClientCommunicationTests.MemoryTempData())
            };
        }

        var denied = await NewPage(AppRoles.Employee).OnGetAsync(project.Id, CancellationToken.None);
        check(denied is ForbidResult, "Project Workspace denies an unrelated employee");
        var owner = NewPage(AppRoles.Employee, "owner");
        check(await owner.OnGetAsync(project.Id, CancellationToken.None) is PageResult && !owner.CanEdit,
            "Project Workspace lets the assigned employee read their project");

        var admin = NewPage(AppRoles.Admin);
        var unverified = new ProjectGoLive
        {
            OrderSent = true,
            WelcomeSent = true,
            BillingReady = true,
            InventoryReady = true,
            SupportReady = true,
            Evidence = "Folios y fechas registrados"
        };
        await admin.OnPostGoLiveAsync(project.Id, 0, unverified, true, CancellationToken.None);
        check(project.Status == ProjectStatus.Open && !await db.Set<ProjectWorkspace>().AnyAsync(),
            "Project Workspace cannot close without proof of a signed order");

        var foreignOrder = new ServiceOrder { Client = customer, Title = "Orden fuera del proyecto", Status = ServiceOrderStatus.Finalized, PublicToken = Guid.NewGuid().ToString("N") };
        db.ServiceOrders.Add(foreignOrder);
        await db.SaveChangesAsync();
        unverified.OrderId = foreignOrder.Id;
        unverified.ExternalOrderEvidence = "Referencia manual";
        await admin.OnPostGoLiveAsync(project.Id, 0, unverified, true, CancellationToken.None);
        check(project.Status == ProjectStatus.Open && !await db.Set<ProjectWorkspace>().AnyAsync(),
            "Project Workspace rejects an order outside the project even when external evidence is present");

        var installation = new ServiceOrder
        {
            Client = customer,
            Project = project,
            Status = ServiceOrderStatus.Finalized,
            PublicToken = Guid.NewGuid().ToString("N"),
            Signatures =
            [
                new() { Role = SignatureRole.Client, StoragePath = "test-client.png" },
                new() { Role = SignatureRole.Technician, StoragePath = "test-tech.png" }
            ],
            Title = "Orden de instalación"
        };
        db.ServiceOrders.Add(installation);
        await db.SaveChangesAsync();
        unverified.OrderId = installation.Id;
        unverified.ExternalOrderEvidence = null;
        unverified.SupportReady = false;
        await admin.OnPostGoLiveAsync(project.Id, 0, unverified, false, CancellationToken.None);
        var workspace = await db.Set<ProjectWorkspace>().SingleAsync();
        check(workspace.Revision == 1 && !workspace.GetGoLive().SupportReady, "Project Workspace saves incomplete Go Live preparation");

        unverified.SupportReady = true;
        var stale = NewPage(AppRoles.Admin);
        await stale.OnPostGoLiveAsync(project.Id, 0, unverified, true, CancellationToken.None);
        check(project.Status == ProjectStatus.Open && workspace.Revision == 1, "Project Workspace rejects stale Go Live submissions");
        await admin.OnPostGoLiveAsync(project.Id, 1, unverified, true, CancellationToken.None);
        check(project.Status == ProjectStatus.Closed && workspace.GoLiveAt == project.ClosedAt
            && workspace.GetGoLive().OrderId == installation.Id && workspace.GoLiveBy == "manager"
            && await db.Set<ProjectWorkspaceEvent>().CountAsync() == 2, "Go Live closes once and records the evidence, actor and events");

        var adminPlan = new PlanModel(db, new Actions(), connections) { PageContext = admin.PageContext, TempData = admin.TempData };
        await adminPlan.OnGetAsync(project.Id, "cronograma", null, null, false, null, CancellationToken.None);
        check(!adminPlan.CanEdit && !adminPlan.CanConnect, "Project Plan is read-only after Go Live");

        var outsider = NewPage(AppRoles.Employee);
        var outsiderPlan = new PlanModel(db, new Actions(), connections) { PageContext = outsider.PageContext };
        check(await outsiderPlan.OnGetAsync(project.Id, null, null, null, false, null, CancellationToken.None) is ForbidResult,
            "Project Plan does not expose linked OpenProject data to an unrelated user");

        var archive = new Project
        {
            Client = customer, AssignedUserId = project.AssignedUserId, Title = "Entrega anterior",
            Status = ProjectStatus.Closed, StartDate = project.StartDate
        };
        db.Projects.Add(archive);
        workspace.OpenProjectId = 42;
        await db.SaveChangesAsync();
        var hub = new IndexModel(db, new Actions()) { PageContext = admin.PageContext, PageNumber = int.MaxValue, Search = "acceso", ClientId = customer.Id };
        await hub.OnGetAsync(CancellationToken.None);
        check(hub.Rows.Single().Id == project.Id && hub.Rows.Single().HasPlan && hub.Totals.Linked == 1
            && hub.PageNumber == 1, "Project hub opens integrated projects and applies client, search and paging filters");
        var history = new IndexModel(db, new Actions()) { PageContext = admin.PageContext, Scope = "historial" };
        await history.OnGetAsync(CancellationToken.None);
        check(history.Rows.Single().Id == archive.Id, "Project hub separates history without removing the legacy project");
        var isolated = new IndexModel(db, new Actions()) { PageContext = outsider.PageContext, Scope = "historial" };
        await isolated.OnGetAsync(CancellationToken.None);
        check(isolated.Rows.Count == 0 && isolated.Clients.Count == 0, "Project hub does not show history or client names to unrelated users");

        fixtures["Projects:Nextcloud:BaseUrl"] = "https://files.example.test";
        fixtures["Projects:Nextcloud:UserName"] = "integration";
        fixtures["Projects:Nextcloud:AppPassword"] = "fixture-password";
        var files = new PreviewFilesFixture();
        var preview = NewPage(AppRoles.Employee, "owner", new ScheduleFactory(files));
        check(await preview.OnGetAsync(project.Id, CancellationToken.None) is PageResult
            && preview.PlanPreview?.Items.Single().Subject == "Integrar enlace"
            && preview.DocumentPreview?.Entries.Single().Name == "Entrega.pdf",
            "Project workspace reads the real plan and its private document list into the overview");
        check(await NewPage(AppRoles.Employee, docsFactory: new ScheduleFactory(files)).OnGetAsync(project.Id, CancellationToken.None) is ForbidResult
            && files.Reads == 1, "Project workspace checks access before reading the remote plan or document list");
    }

    private static async Task RunPlanAsync(IConfiguration configuration, Action<bool, string> check)
    {
        var fixture = new PlanFixture();
        var plan = new ProjectWorkspaceConnections(new ScheduleFactory(fixture), configuration);
        var id = Guid.Parse("f0bd10b0-dc5c-422e-93cc-59f0d47f1a8f");
        var project = await plan.CreatePlanProjectAsync(id, "Red comercial", "Instalar", CancellationToken.None);
        check(project.Id == 42 && fixture.ProjectIsPrivate && fixture.ProjectIdentifier == $"hn-{id:N}",
            "Project Plan validates and creates a private OpenProject work plan with a recoverable identifier");
        var retry = await plan.CreatePlanProjectAsync(id, "Red comercial", "Instalar", CancellationToken.None);
        check(retry == project && fixture.PlanCreationCount == 1,
            "Project Plan recovers a private project after retry instead of creating a duplicate");

        var editor = await plan.GetPlanFormAsync(42, 19, null, CancellationToken.None);
        check(editor.Package.LockVersion == 7 && editor.EditProgress && editor.EditStart && editor.EditDue
            && editor.Statuses.Select(x => x.Id).SequenceEqual(new long[] { 1, 5 }),
            "Project Plan reads editable fields and allowed status transitions from the OpenProject form");

        var changes = new ProjectWorkspaceConnections.PlanChanges("Visita", "## Revisión", new DateOnly(2026, 12, 5),
            new DateOnly(2026, 12, 7), null, 5, 70);
        var updated = await plan.SaveWorkPackageAsync(42, 19, 7, changes, CancellationToken.None);
        check(updated == 19 && fixture.PatchCount == 1 && fixture.PatchPayload.GetProperty("lockVersion").GetInt32() == 7
            && fixture.PatchPayload.GetProperty("startDate").GetString() == "2026-12-05"
            && fixture.PatchPayload.GetProperty("percentageDone").GetInt32() == 70
            && fixture.PatchPayload.GetProperty("description").GetProperty("raw").GetString() == "## Revisión"
            && fixture.PatchPayload.GetProperty("_links").GetProperty("status").GetProperty("href").GetString() == "/api/v3/statuses/5",
            "Project Plan writes changed dates, progress, raw Markdown, and the allowed status using the submitted lockVersion");

        var blocked = false;
        try { await plan.SaveWorkPackageAsync(42, 19, 6, changes, CancellationToken.None); }
        catch (ProjectWorkspaceConnections.PlanRequestException ex) { blocked = ex.StatusCode == HttpStatusCode.Conflict; }
        check(blocked && fixture.PatchCount == 1, "Project Plan prevents stale edits from reaching PATCH");
        blocked = false;
        try { await plan.SaveWorkPackageAsync(99, 19, 7, changes, CancellationToken.None); }
        catch (ProjectWorkspaceConnections.PlanRequestException ex) { blocked = ex.StatusCode == HttpStatusCode.NotFound; }
        check(blocked && fixture.PatchCount == 1, "Project Plan prevents edits to packages in a different linked project");

        var created = await plan.SaveWorkPackageAsync(42, null, null,
            changes with { Subject = "Programar con NOC", TypeId = 2 }, CancellationToken.None);
        check(created == 20 && fixture.CreateCount == 1 && !fixture.CreatePayload.TryGetProperty("lockVersion", out _)
            && fixture.CreatePayload.GetProperty("_links").GetProperty("type").GetProperty("href").GetString() == "/api/v3/types/2",
            "Project Plan completes work package creation with the selected type through the native project API");
    }

    private sealed class Actions : IActionAccessService
    {
        public Task<HashSet<string>> GetAllowedActionsAsync(ClaimsPrincipal user) => Task.FromResult(new HashSet<string>());
        public Task<bool> HasActionAsync(ClaimsPrincipal user, string actionKey) => Task.FromResult(false);
    }

    private sealed class ScheduleFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class PlanFixture : HttpMessageHandler
    {
        private const string Package = """
            {
              "id": 19, "lockVersion": 7, "subject": "Visita", "percentageDone": 20,
              "startDate": "2026-12-04", "dueDate": "2026-12-06", "description": { "raw": "" },
              "_links": { "project": { "href": "/api/v3/workspaces/42" }, "type": { "href": "/api/v3/types/2", "title": "Tarea" },
                          "status": { "href": "/api/v3/statuses/1", "title": "Nueva" } }
            }
            """;
        private const string FormSchema = """
            {
              "subject": { "writable": true }, "description": { "writable": true },
              "startDate": { "writable": true }, "dueDate": { "writable": true }, "percentageDone": { "writable": true },
              "type": { "writable": true, "_links": { "allowedValues": [{ "href": "/api/v3/types/2", "title": "Tarea" }] } },
              "status": { "writable": true, "_embedded": { "allowedValues": [{ "id": 1, "name": "Nueva" }, { "id": 5, "name": "Activa" }] } }
            }
            """;
        public bool ProjectIsPrivate { get; private set; }
        public string? ProjectIdentifier { get; private set; }
        public int PlanCreationCount { get; private set; }
        public int PatchCount { get; private set; }
        public int CreateCount { get; private set; }
        public JsonElement PatchPayload { get; private set; }
        public JsonElement CreatePayload { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            var body = request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(ct);
            using var json = JsonDocument.Parse(body);
            var payload = json.RootElement;
            if (request.Method == HttpMethod.Post && path.EndsWith("/api/v3/projects/form"))
                return PlanCreationCount == 0
                    ? Respond(""" { "_type": "Form", "_embedded": { "validationErrors": {} } } """)
                    : Respond(""" { "_type": "Form", "_embedded": { "validationErrors": { "identifier": {} } } } """);
            if (request.Method == HttpMethod.Post && path.EndsWith("/api/v3/projects"))
            {
                ProjectIsPrivate = payload.GetProperty("public").ValueKind == JsonValueKind.False;
                ProjectIdentifier = payload.GetProperty("identifier").GetString();
                PlanCreationCount++;
                return Respond(JsonSerializer.Serialize(new { _type = "Project", id = 42, name = "Red comercial", identifier = ProjectIdentifier }));
            }
            if (request.Method == HttpMethod.Get && path.EndsWith("/api/v3/projects")
                && Uri.UnescapeDataString(uri.Query).Contains(ProjectIdentifier!, StringComparison.Ordinal))
                return Respond(JsonSerializer.Serialize(new
                {
                    _embedded = new
                    {
                        elements = new[] { new { _type = "Project", id = 42, name = "Red comercial", identifier = ProjectIdentifier, @public = false } }
                    }
                }));
            if (request.Method == HttpMethod.Post && path.EndsWith("/work_packages/form"))
            {
                var pending = Package.Replace("\"subject\": \"Visita\"", "\"subject\": \"\"", StringComparison.Ordinal);
                return Respond($$""" { "_embedded": { "schema": {{FormSchema}}, "payload": {{pending}}, "validationErrors": {} } } """);
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/work_packages/19/form"))
                return Respond($$""" { "_embedded": { "schema": {{FormSchema}}, "payload": {{Package}}, "validationErrors": {} } } """);
            if (request.Method == HttpMethod.Get && path.EndsWith("/work_packages/19"))
                return Respond(Package);
            if (request.Method == HttpMethod.Patch && path.EndsWith("/work_packages/19") && uri.Query == "?notify=false")
            {
                PatchPayload = payload.Clone();
                PatchCount++;
                return Respond(Package);
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/workspaces/42/work_packages") && uri.Query == "?notify=false")
            {
                CreatePayload = payload.Clone();
                CreateCount++;
                return Respond(""" { "id": 20 } """);
            }
            throw new InvalidOperationException($"Unexpected fixture endpoint {request.Method} {uri.PathAndQuery}");
        }

        private static HttpResponseMessage Respond(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json) };
    }

    private sealed class OpenProjectFixture : HttpMessageHandler
    {
        public string? Path { get; private set; }
        public string? Token { get; private set; }
        public string? ApiAuthority { get; private set; }
        public string? Host { get; private set; }
        public string? ForwardedProto { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Path = request.RequestUri?.PathAndQuery;
            Token = request.Headers.Authorization?.ToString();
            ApiAuthority = request.RequestUri?.Authority;
            Host = request.Headers.Host;
            ForwardedProto = request.Headers.TryGetValues("X-Forwarded-Proto", out var values) ? values.SingleOrDefault() : null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    { "total": 1, "_embedded": { "elements": [
                        { "subject": "Integrar enlace", "startDate": "2026-12-04", "dueDate": "2026-12-05",
                          "_links": { "status": { "title": "New" }, "assignee": { "title": "Técnico" } } }
                    ] } }
                    """)
            });
        }
    }

    private sealed class PreviewFilesFixture : HttpMessageHandler
    {
        public int Reads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Reads++;
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method.Method != "PROPFIND" || !path.StartsWith("/remote.php/dav/files/integration/HNControl/Projects/"))
                throw new InvalidOperationException("Expected a read from the project folder.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.MultiStatus)
            {
                Content = new StringContent($$"""
                    <d:multistatus xmlns:d="DAV:">
                     <d:response><d:href>{{path}}</d:href>
                      <d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
                     </d:response>
                     <d:response><d:href>{{path}}Entrega.pdf</d:href>
                      <d:propstat><d:prop><d:resourcetype/></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
                     </d:response>
                    </d:multistatus>
                    """)
            });
        }
    }
}
