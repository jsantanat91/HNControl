using System.Net;
using System.Text.Json;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OrderCreate = HNControl.Web.Pages.Admin.ServiceOrders.CreateModel;
using OrderEdit = HNControl.Web.Pages.Admin.ServiceOrders.EditModel;
using ProjectCreate = HNControl.Web.Pages.Projects.CreateModel;
using ProjectEdit = HNControl.Web.Pages.Projects.EditModel;

internal static class RelatedFormDataTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var services = new ServiceCollection();
        services.AddLogging(); services.AddMvcCore();
        using var provider = services.BuildServiceProvider();
        T Page<T>(T page) where T : PageModel
        {
            var http = new DefaultHttpContext { RequestServices = provider };
            page.PageContext = new PageContext { HttpContext = http };
            page.TempData = new TempDataDictionary(http, new ClientCommunicationTests.MemoryTempData());
            return page;
        }
        var client = new Client { Name = "Cliente A", ClientCode = "HN-A", IsActive = true };
        var other = new Client { Name = "Cliente B", ClientCode = "HN-B", IsActive = true };
        var employee = new EmployeeProfile { UserId = "forms-user", FullName = "Responsable" };
        db.Users.Add(new ApplicationUser { Id = employee.UserId, UserName = "forms@example.test" });
        db.EmployeeProfiles.Add(employee);
        var project = new Project { Client = client, AssignedUserId = employee.UserId, Title = "Proyecto A" };
        var foreignProject = new Project { Client = other, AssignedUserId = employee.UserId, Title = "Proyecto B" };
        var contract = new ClientServiceContract { Client = client, Project = project, Label = "Internet", ContractNumber = "HN-A-01", BranchAddress = "Sucursal A" };
        var unlinked = new ClientServiceContract { Client = client, Label = "WiFi" };
        var foreignContract = new ClientServiceContract { Client = other, Project = foreignProject, Label = "Otro cliente" };
        var order = new ServiceOrder { Client = client, Project = project, ClientServiceContract = contract, Title = "Visita", StartedAt = DateTime.UtcNow.Date, EstimatedEndDate = DateTime.UtcNow.Date.AddDays(1) };
        db.AddRange(client, other, project, foreignProject, contract, unlinked, foreignContract, order);
        await db.SaveChangesAsync();

        var fresh = Page(new OrderCreate(db, null!));
        await fresh.OnGetAsync();
        check(fresh.Input.ClientId == Guid.Empty && !fresh.ContractItems.Any(), "Nueva orden exige elegir cliente sin seleccionar el primero automáticamente");
        var deepLink = Page(new OrderCreate(db, null!));
        await deepLink.OnGetAsync(client.Id, contractId: contract.Id);
        check(deepLink.Input.ClientId == client.Id && deepLink.Input.ProjectId == project.Id && deepLink.Input.ClientServiceContractId == contract.Id,
            "Crear orden desde contrato hereda cliente, contrato y proyecto");
        check(deepLink.ProjectItems.Any(x => x.Selected && x.Value == project.Id.ToString()) && deepLink.ContractItems.Any(x => x.Selected && x.Value == contract.Id.ToString()),
            "La primera respuesta HTML ya incluye las opciones seleccionadas");
        deepLink.ModelState.AddModelError("Input.Title", "Falta título");
        check(await deepLink.OnPostAsync() is PageResult && deepLink.ContractItems.Any(x => x.Selected && x.Value == contract.Id.ToString()),
            "Un error de validación al crear conserva proyecto y contrato");
        var mismatched = Page(new OrderCreate(db, null!));
        await mismatched.OnGetAsync(client.Id, foreignProject.Id, foreignContract.Id);
        check(mismatched.Input.ProjectId == null && mismatched.Input.ClientServiceContractId == null,
            "Los enlaces no precargan proyectos ni contratos de otro cliente");
        var choices = await ServiceOrderFormData.ContractsAsync(db, client.Id, project.Id);
        check(choices.Count == 2 && choices.All(x => x.Id != foreignContract.Id) && choices.Single(x => x.Id == contract.Id).Address == "Sucursal A",
            "Los datos del contrato se consultan por cliente y proyecto sin mezclar otras cuentas");
        var start = new DateTime(2026, 11, 5);
        check(await ServiceOrderFormData.ValidateAsync(db, client.Id, foreignProject.Id, null, start, start) != null,
            "Backend rechaza un proyecto de otro cliente aunque no se ligue contrato");
        check(await ServiceOrderFormData.ValidateAsync(db, client.Id, null, foreignContract.Id, start, start) != null,
            "Backend rechaza un contrato de otro cliente");
        check(await ServiceOrderFormData.ValidateAsync(db, client.Id, project.Id, contract.Id, start, start.AddDays(-1)) != null
            && await ServiceOrderFormData.ValidateAsync(db, client.Id, project.Id, contract.Id, start, start) == null,
            "La orden admite atención en un día y rechaza fechas invertidas");

        var edit = Page(new OrderEdit(db));
        await edit.OnGetAsync(order.Id);
        check(edit.Input!.StartDate == order.StartedAt!.Value.Date && edit.Input.ExpectedEndDate == order.EstimatedEndDate!.Value.Date,
            "Editar una orden conserva los días programados sin desplazarlos por zona horaria");
        check(edit.ProjectItems.Any(x => x.Selected && x.Value == project.Id.ToString()) && edit.ContractItems.Any(x => x.Selected && x.Value == contract.Id.ToString()),
            "Editar orden renderiza y conserva sus relaciones existentes");
        edit.ModelState.AddModelError("Input.StartDate", "Fecha inválida capturada");
        check(await edit.OnPostAsync() is PageResult && edit.ModelState.ContainsKey("Input.StartDate") && edit.ContractItems.Any(x => x.Selected),
            "Editar orden conserva errores de captura y selección, sin guardar valores de fecha inválidos");

        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var http = provider.GetService<IHttpClientFactory>() ?? new NoRemoteCalls();
        var provisioner = new ProjectWorkspaceProvisioner(db, new ProjectWorkspaceConnections(http, configuration),
            new NextcloudProjectDocuments(http, configuration), NullLogger<ProjectWorkspaceProvisioner>.Instance);
        var createProject = Page(new ProjectCreate(db, provisioner, new EphemeralDataProtectionProvider(), NullLogger<ProjectCreate>.Instance));
        await createProject.OnGetAsync(client.Id);
        createProject.Input.ClientId = client.Id;
        createProject.Input.Title = "Validación de contratos";
        createProject.Input.ResponsibleUserId = employee.UserId;
        createProject.Input.ContractIds = [foreignContract.Id];
        check(await createProject.OnPostAsync(CancellationToken.None) is PageResult && createProject.ModelState.ContainsKey("Input.ContractIds"),
            "Crear proyecto rechaza contratos que pertenecen a otro cliente");
        createProject.ModelState.Clear();
        createProject.Input.ContractIds = [unlinked.Id];
        var created = await createProject.OnPostAsync(CancellationToken.None);
        var retry = await createProject.OnPostAsync(CancellationToken.None);
        var saved = await db.Projects.AsNoTracking().SingleAsync(p => p.Title == createProject.Input.Title);
        await db.Entry(unlinked).ReloadAsync();
        check(created is RedirectToPageResult { PageName: "/Projects/Workspace" } && retry is RedirectToPageResult
            && unlinked.ProjectId == saved.Id && await db.Set<ProjectWorkspace>().AnyAsync(w => w.ProjectId == saved.Id)
            && createProject.TempData["ProjectWarning"] is string,
            "El alta conserva el cliente y contrato, abre el expediente con conexiones pendientes y un reenvío evita duplicados");

        configuration["Projects:OpenProject:BaseUrl"] = "https://planning.example.test";
        configuration["Projects:OpenProject:ApiKey"] = "fixture-credential";
        using var plan = new PlanFixture();
        var planProvisioner = new ProjectWorkspaceProvisioner(db, new ProjectWorkspaceConnections(plan, configuration),
            new NextcloudProjectDocuments(http, configuration), NullLogger<ProjectWorkspaceProvisioner>.Instance);
        var partial = await planProvisioner.PrepareAsync(saved.Id, "Test", CancellationToken.None);
        var recovered = await planProvisioner.PreparePlanAsync(saved.Id, "Test", CancellationToken.None);
        check(partial.Plan == ProjectWorkspaceProvisioner.State.Ready && partial.Documents == ProjectWorkspaceProvisioner.State.NotConfigured
            && recovered == ProjectWorkspaceProvisioner.State.Ready && plan.Created == 1 && plan.Identifier == $"hn-{saved.Id:N}"
            && await db.Set<ProjectWorkspace>().AnyAsync(w => w.ProjectId == saved.Id && w.OpenProjectId == 52),
            "El plan se recupera desde el expediente con su identificador privado y queda vinculado aunque los documentos estén pendientes");
        var editProject = Page(new ProjectEdit(db));
        await editProject.OnGetAsync(project.Id);
        check(editProject.ContractItems.Any(x => x.Selected && x.Value == contract.Id.ToString()),
            "Editar proyecto conserva sus contratos seleccionados en la lista múltiple");
        editProject.Input.ClientId = other.Id;
        editProject.Input.ContractIds = [foreignContract.Id];
        var result = await editProject.OnPostAsync();
        await db.Entry(contract).ReloadAsync(); await db.Entry(foreignContract).ReloadAsync();
        check(result is PageResult && contract.ProjectId == project.Id && foreignContract.ProjectId == foreignProject.Id,
            "Un proyecto con una orden vinculada conserva el cliente y no mueve contratos entre expedientes");
    }

    private sealed class NoRemoteCalls : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("No hay servicios remotos en esta prueba.");
    }

    private sealed class PlanFixture : HttpMessageHandler, IHttpClientFactory
    {
        public int Created { get; private set; }
        public string? Identifier { get; private set; }
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method != HttpMethod.Post) throw new InvalidOperationException("El plan ya está vinculado.");
            if (path == "/api/v3/projects/form") return Reply("""{"_type":"Form","_embedded":{"validationErrors":{}}}""");
            if (path != "/api/v3/projects") throw new InvalidOperationException("Ruta de planificación inesperada.");
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            if (body.RootElement.GetProperty("public").GetBoolean()) throw new InvalidOperationException("El plan debe ser privado.");
            Identifier = body.RootElement.GetProperty("identifier").GetString();
            Created++;
            return Reply(JsonSerializer.Serialize(new { _type = "Project", id = 52, name = "Plan de prueba", identifier = Identifier }));
        }

        private static HttpResponseMessage Reply(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json) };
    }
}
