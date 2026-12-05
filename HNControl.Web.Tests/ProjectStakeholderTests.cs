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

internal static class ProjectStakeholderTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var client = new Client { Name = "Cliente de prueba", ClientCode = "TEST-STAKE-01", OwnerUserId = "manager" };
        var otherClient = new Client { Name = "Otro cliente", ClientCode = "TEST-STAKE-02" };
        var employee = new EmployeeProfile { UserId = "manager", FullName = "Responsable" };
        var project = new Project { Client = client, AssignedEmployee = employee, AssignedUserId = employee.UserId, Title = "Proyecto" };
        var secondProject = new Project { Client = client, AssignedEmployee = employee, AssignedUserId = employee.UserId, Title = "Otro proyecto" };
        var legacyProject = new Project { Client = client, AssignedEmployee = employee, AssignedUserId = employee.UserId, Title = "Histórico" };
        db.Projects.AddRange(project, secondProject, legacyProject);
        var contact = new ClientContact { Client = client, Name = "Ana Pruebas", Email = "ana@example.test", Role = "Compras", IsPrimary = true };
        var invalid = new ClientContact { Client = client, Name = "Sin correo" };
        var foreign = new ClientContact { Client = otherClient, Name = "Otro contacto", Email = "otro@example.test" };
        db.ClientContacts.AddRange(contact, invalid, foreign);
        var oldId = Guid.NewGuid();
        var legacyWorkspace = new ProjectWorkspace
        {
            ProjectId = legacyProject.Id,
            StakeholdersJson = JsonSerializer.Serialize(new[] { new { Id = oldId, Name = "Contacto histórico", Role = "Solicitante", Email = "" } })
        };
        db.Set<ProjectWorkspace>().Add(legacyWorkspace);
        await db.SaveChangesAsync();

        var configuration = new ConfigurationBuilder().Build();
        var httpClient = new OfflineClientFactory();
        WorkspaceModel NewPage(string role, params string[] permissions)
        {
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.Role, role), new Claim(ClaimTypes.NameIdentifier, "manager"), new Claim(ClaimTypes.Name, "manager")],
                "test");
            var http = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
            return new WorkspaceModel(db, new Actions(permissions),
                new ProjectWorkspaceConnections(httpClient, configuration), new NextcloudProjectDocuments(httpClient, configuration))
            {
                PageContext = new PageContext { HttpContext = http },
                TempData = new TempDataDictionary(http, new ClientCommunicationTests.MemoryTempData())
            };
        }

        var denied = NewPage(AppRoles.Employee, AppActions.ProjectsEdit);
        await denied.OnGetAsync(project.Id, CancellationToken.None);
        check(denied.AvailableContacts.Count == 0 && !denied.CanChooseClientContact && !denied.CanAddClientContact,
            "Project permission alone does not expose the client address book");
        await denied.OnPostStakeholderAsync(project.Id, 0, new() { ClientContactId = contact.Id, Role = "Firma" }, CancellationToken.None);
        check(denied.StakeholderError?.Contains("acceso") == true, "Project handlers also enforce client contact access");

        var admin = NewPage(AppRoles.Admin);
        await admin.OnPostStakeholderAsync(project.Id, 0, new() { ClientContactId = foreign.Id, Role = "Firma" }, CancellationToken.None);
        check(admin.StakeholderError?.Contains("este cliente") == true, "Stakeholder import rejects other clients' contact IDs");
        await admin.OnPostStakeholderAsync(project.Id, 0,
            new() { Name = "Nombre de prueba", Email = "Persona <nombre@example.test>", Role = "Firma" }, CancellationToken.None);
        check(admin.StakeholderError?.Contains("correo electrónico válido") == true, "Stakeholder signing requires an address, without display names");

        var owner = NewPage(AppRoles.Employee, AppActions.ProjectsEdit, AppActions.ClientsViewOwn);
        await owner.OnGetAsync(project.Id, CancellationToken.None);
        check(owner.CanChooseClientContact && !owner.CanAddClientContact && owner.AvailableContacts.Single().Id == contact.Id,
            "Project editors with access to their own client can select eligible contacts only");
        await owner.OnPostStakeholderAsync(project.Id, 0,
            new() { Name = "Nuevo contacto", Email = "nuevo@example.test", Role = "Firma" }, CancellationToken.None);
        check(owner.StakeholderError?.Contains("permiso") == true, "Changing the client address book requires client editing permission");
        check(await owner.OnPostStakeholderAsync(project.Id, 0, new() { ClientContactId = contact.Id, Role = "Firma" }, CancellationToken.None)
            is RedirectToPageResult { Fragment: "interesados" }, "Existing client contacts can be linked directly in a project");
        var workspace = await db.Set<ProjectWorkspace>().SingleAsync(x => x.ProjectId == project.Id);
        check(workspace.GetStakeholders().Single() is { ClientContactId: var linkedId, Name: "Ana Pruebas", Role: "Firma", Email: "ana@example.test" }
            && linkedId == contact.Id && contact.Role == "Compras",
            "Project stores the client contact ID and keeps the project role separate from the address book");

        await admin.OnPostStakeholderAsync(project.Id, 1,
            new() { Name = "Nombre distinto", Email = "ANA@example.test", Role = "Firma" }, CancellationToken.None);
        check(admin.StakeholderError?.Contains("otro nombre") == true && workspace.Revision == 1 && contact.Name == "Ana Pruebas",
            "A matching address never rewrites the name of an existing contact");
        await admin.OnPostStakeholderAsync(project.Id, 1, new() { ClientContactId = contact.Id, Role = "Aprobación" }, CancellationToken.None);
        check(admin.StakeholderError?.Contains("Ya hay") == true && workspace.Revision == 1, "Duplicate signing addresses are rejected within the project");

        var input = new WorkspaceModel.StakeholderInput { Name = " Beatriz Pruebas ", Email = " Beatriz@example.test ", Role = "Aprobación" };
        await admin.OnPostStakeholderAsync(project.Id, 0, input, CancellationToken.None);
        check(admin.StakeholderError?.Contains("expediente cambió") == true && await db.ClientContacts.CountAsync() == 3,
            "An out-of-date project form does not create an orphan client contact");
        await admin.OnPostStakeholderAsync(project.Id, 1, input, CancellationToken.None);
        var created = await db.ClientContacts.SingleAsync(x => x.Name == "Beatriz Pruebas");
        var newStakeholder = workspace.GetStakeholders().Single(x => x.ClientContactId == created.Id);
        check(created.ClientId == client.Id && created.Email == "Beatriz@example.test" && workspace.Revision == 2
            && await db.Set<ProjectWorkspaceEvent>().AnyAsync(x => x.Action == "Interesado registrado · Beatriz Pruebas" && x.Actor == "manager"),
            "Adding a stakeholder creates the client contact and records a named audit event");

        await admin.OnPostStakeholderAsync(secondProject.Id, 0,
            new() { Name = "beatriz pruebas", Email = "beatriz@example.test", Role = "Operación" }, CancellationToken.None);
        var secondWorkspace = await db.Set<ProjectWorkspace>().SingleAsync(x => x.ProjectId == secondProject.Id);
        check(secondWorkspace.GetStakeholders().Single().ClientContactId == created.Id && await db.ClientContacts.CountAsync() == 4,
            "Another project reuses the client contact case-insensitively");
        await owner.OnPostStakeholderAsync(project.Id, 2,
            new() { StakeholderId = newStakeholder.Id, Role = "Validación" }, CancellationToken.None);
        check(workspace.GetStakeholders().Find(x => x.Id == newStakeholder.Id) is { Role: "Validación", ClientContactId: var editId }
            && editId == created.Id && created.Role == "Aprobación",
            "Editing participation preserves the linked contact and its address book role");
        await admin.OnPostRemoveStakeholderAsync(project.Id, 3, newStakeholder.Id, CancellationToken.None);
        check(workspace.GetStakeholders().Count == 1 && await db.ClientContacts.AnyAsync(x => x.Id == created.Id)
            && await db.Set<ProjectWorkspaceEvent>().AnyAsync(x => x.Action == "Interesado retirado · Beatriz Pruebas"),
            "Removing a stakeholder affects only the project and leaves a named audit event");

        check(legacyWorkspace.GetStakeholders().Single().ClientContactId is null, "Earlier stakeholder JSON loads without a contact reference");
        await admin.OnPostStakeholderAsync(legacyProject.Id, 0,
            new() { StakeholderId = oldId, Name = "Contacto histórico", Email = "historico@example.test", Role = "Solicitante" }, CancellationToken.None);
        check(legacyWorkspace.GetStakeholders().Single() is { Id: var savedId, ClientContactId: not null }
            && savedId == oldId, "Earlier stakeholder records can gain a valid address and contact reference without replacing their IDs");
    }

    private sealed class Actions(string[] allowed) : IActionAccessService
    {
        public Task<HashSet<string>> GetAllowedActionsAsync(ClaimsPrincipal user) => Task.FromResult(allowed.ToHashSet());
        public Task<bool> HasActionAsync(ClaimsPrincipal user, string actionKey) => Task.FromResult(allowed.Contains(actionKey));
    }

    private sealed class OfflineClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("This test does not use network services.");
    }
}
