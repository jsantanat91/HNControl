using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Pages.Clients;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

internal static class SupportTicketLinksTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var ct = CancellationToken.None;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var client = new Client { Name = "Empresa de prueba", ClientCode = "HN-TEST-01", OwnerUserId = "owner", IsActive = true,
            Email = "democliente@example.test", ContactName = "Contacto demo" };
        var other = new Client { Name = "Empresa D", ClientCode = "HN-TEST-02", IsActive = true };
        var contact = new ClientContact { Client = client, Name = "Contacto demo", Email = "democliente@example.test", IsPrimary = true };
        var otherContact = new ClientContact { Client = other, Name = "Contacto externo", Email = "otro@example.test" };
        var ownService = new ServiceInventoryItem { Client = client, Name = "Fibra", IsActive = true };
        var otherService = new ServiceInventoryItem { Client = other, Name = "Otro servicio", IsActive = true };
        db.AddRange(client, other, contact, otherContact, ownService, otherService);
        await db.SaveChangesAsync();
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SupportIntegration:ApiKey"] = "test-shared-directory-credential-01",
            ["SupportTickets:ApiKey"] = "test-specific-tickets-credential-02"
        }).Build();
        using var fixture = new SupportFixture(client.Id);
        using var http = new HttpClient(fixture, disposeHandler: false);
        var support = new SupportTicketsApi(http, settings);
        SupportModel Page(string actor, string role, params string[] keys)
        {
            var metadata = new EmptyModelMetadataProvider();
            var context = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, actor), new Claim(ClaimTypes.Name, actor), new Claim(ClaimTypes.Role, role)], "test")) };
            return new SupportModel(db, new TestActions(keys), support)
            {
                MetadataProvider = metadata,
                PageContext = new PageContext { HttpContext = context, ViewData = new ViewDataDictionary(metadata, new ModelStateDictionary()) },
                TempData = new TempDataDictionary(context, new ClientCommunicationTests.MemoryTempData())
            };
        }

        var denied = Page("outsider", AppRoles.Employee, AppActions.ClientsViewOwn);
        check(await denied.OnGetAsync(client.Id, null, false, ct) is ForbidResult && fixture.Calls == 0,
            "Tickets Support: permisos de cartera impiden consultar otro cliente incluso por URL directa");
        var owner = Page("owner", AppRoles.Employee, AppActions.ClientsViewOwn);
        owner.Fragment = true;
        owner.PageNumber = 99;
        check(await owner.OnGetAsync(client.Id, null, false, ct) is PartialViewResult && owner.List?.Tickets.Single().Number == "HN-0008"
            && owner.List.Pagination.Page == 1 && !owner.CanCreate && owner.Response.Headers["X-HN-Support-Fragment"] == "1",
            "Tickets Support: pestaña de sólo lectura y página ajustada mantienen el folio correcto");
        check(fixture.LastKey == "test-specific-tickets-credential-02", "Tickets Support: la credencial dedicada tiene prioridad sobre la compartida");
        check(await owner.OnGetAsync(client.Id, 8, false, ct) is PartialViewResult && owner.Detail?.Messages.Single().Body == "Consulta pública"
            && owner.SupportUrl?.AbsoluteUri == "https://support.hubnet-solutions.net/admin?ticket=8", "Tickets Support: detalle de folio y vínculo de origen");
        check(await owner.OnGetAsync(client.Id, 99, false, ct) is NotFoundResult, "Tickets Support: no se muestra un ticket fuera del cliente");
        check(await owner.OnPostCreateAsync(client.Id, ct) is ForbidResult, "Tickets Support: lectura de cartera no autoriza crear tickets");

        var editor = Page("admin", AppRoles.Admin);
        editor.Fragment = true;
        await editor.OnGetAsync(client.Id, null, true, ct);
        check(editor.Input.ContactId == contact.Id.ToString() && editor.Services.Select(x => x.Id).SequenceEqual([ownService.Id]),
            "Tickets Support: formulario usa IDs de contactos y servicios del cliente igual que su directorio");
        editor.Input.ContactId = otherContact.Id.ToString();
        editor.Input.ServiceId = otherService.Id;
        editor.Input.Subject = "Consulta de prueba";
        editor.Input.Description = "Detalle del incidente de prueba";
        check(await editor.OnPostCreateAsync(client.Id, ct) is PartialViewResult && fixture.Writes == 0,
            "Tickets Support: un contacto y un servicio ajenos nunca se mandan al API");

        var retry = Page("admin", AppRoles.Admin);
        retry.Fragment = true;
        retry.Input = editor.Input;
        retry.Input.ContactId = contact.Id.ToString();
        retry.Input.ServiceId = ownService.Id;
        fixture.BreakOnce = true;
        check(await retry.OnPostCreateAsync(client.Id, ct) is PartialViewResult && retry.Error?.Contains("misma solicitud") == true,
            "Tickets Support: una respuesta perdida conserva el identificador del formulario");
        check(await retry.OnPostCreateAsync(client.Id, ct) is RedirectToPageResult redirect && (long?)redirect.RouteValues?["ticketId"] == 8
            && fixture.Writes == 2 && fixture.RequestIds.Distinct().Single() == retry.Input.RequestId.ToString()
            && fixture.LastContact == contact.Id.ToString() && fixture.LastService == ownService.Id,
            "Tickets Support: el reintento usa la misma clave y abre el folio recuperado");

        var mainOnly = new Client { Name = "Empresa con correo principal", ClientCode = "HN-TEST-03", IsActive = true,
            Email = "principal@example.test", ContactName = "Titular" };
        db.Add(mainOnly);
        await db.SaveChangesAsync(ct);
        fixture.ContactClient = mainOnly.Id;
        DetailsModel ContactPage(ClaimsPrincipal user, params string[] keys)
        {
            var context = new DefaultHttpContext { User = user };
            context.Request.QueryString = new("?panel=1");
            return new DetailsModel(db, settings, new TestActions(keys), null!, support)
            {
                PageContext = new PageContext { HttpContext = context },
                TempData = new TempDataDictionary(context, new ClientCommunicationTests.MemoryTempData())
            };
        }

        var blocked = ContactPage(denied.User, AppActions.ClientsViewOwn, AppActions.ClientsEdit);
        var viewOnly = ContactPage(owner.User, AppActions.ClientsView);
        check(await blocked.OnPostSyncSupportContactsAsync(mainOnly.Id, ct) is ForbidResult
            && await viewOnly.OnPostSyncSupportContactsAsync(mainOnly.Id, ct) is ForbidResult && fixture.ContactReads == 0,
            "Contactos Support: se requiere permiso de edición sobre la empresa antes de consultar");
        var editorProfile = ContactPage(editor.User);
        var result = await editorProfile.OnPostSyncSupportContactsAsync(mainOnly.Id, ct);
        var imported = await db.ClientContacts.SingleAsync(x => x.ClientId == mainOnly.Id, ct);
        check(result is RedirectToPageResult contactRedirect && contactRedirect.Fragment == "client-contacts"
            && contactRedirect.RouteValues?["panel"] as string == "1" && fixture.ContactReads == 1
            && imported.Name == "Mesa técnica" && imported.Email == "mesa@example.test" && imported.Phone == "5550000000"
            && imported.Role == "Sistemas" && !imported.IsPrimary,
            "Contactos Support: importa una vez, omite el correo principal y los inválidos, y vuelve a la pestaña del modal");
        check(await editorProfile.OnPostSyncSupportContactsAsync(mainOnly.Id, ct) is RedirectToPageResult
            && await db.ClientContacts.CountAsync(x => x.ClientId == mainOnly.Id, ct) == 1
            && editorProfile.TempData["ClientDetailsInfo"] as string == "No hay contactos nuevos de HN Support para esta empresa.",
            "Contactos Support: repetir la sincronización conserva el registro existente");
        check(await editorProfile.OnPostSyncSupportContactsAsync(other.Id, ct) is RedirectToPageResult
            && await db.ClientContacts.CountAsync(x => x.ClientId == other.Id, ct) == 1
            && editorProfile.TempData["ClientDetailsInfoType"] as string == "warning",
            "Contactos Support: empresa sin vínculo produce aviso sin modificar contactos");
    }

    private sealed class TestActions(string[] keys) : IActionAccessService
    {
        public Task<bool> HasActionAsync(ClaimsPrincipal user, string actionKey) => Task.FromResult(keys.Contains(actionKey));
        public Task<HashSet<string>> GetAllowedActionsAsync(ClaimsPrincipal user) => Task.FromResult(keys.ToHashSet());
    }

    private sealed class SupportFixture(Guid clientId) : HttpMessageHandler
    {
        public bool BreakOnce { get; set; }
        public int Calls { get; private set; }
        public int Writes { get; private set; }
        public Guid ContactClient { get; set; }
        public int ContactReads { get; private set; }
        public string? LastContact { get; private set; }
        public Guid? LastService { get; private set; }
        public string? LastKey { get; private set; }
        public List<string> RequestIds { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            LastKey = request.Headers.GetValues(SupportTicketsApi.KeyHeader).Single();
            if (request.RequestUri?.Host == "support.hubnet-solutions.net" && request.Method == HttpMethod.Get
                && request.RequestUri.AbsolutePath == $"/api/integrations/control/clients/{ContactClient:D}/contacts")
            {
                ContactReads++;
                return Json(new { contacts = new[]
                {
                    new { name = "Nombre distinto", email = "PRINCIPAL@EXAMPLE.TEST", phone = "", role = "" },
                    new { name = " Mesa técnica ", email = " mesa@example.test ", phone = " 5550000000 ", role = "Sistemas" },
                    new { name = "Mesa duplicada", email = "MESA@example.test", phone = "", role = "" },
                    new { name = "Inválido", email = "Nombre <otro@example.test>", phone = "", role = "" }
                } });
            }
            if (request.RequestUri?.Host != "support.hubnet-solutions.net" || !request.RequestUri.AbsolutePath.StartsWith($"/api/integrations/control/clients/{clientId:D}/tickets", StringComparison.Ordinal))
                return new(HttpStatusCode.NotFound);
            var ticket = new { id = 8, number = "HN-0008", subject = "Solicitud verificada", status = "OPEN", priority = "MEDIUM" };
            if (request.Method == HttpMethod.Post)
            {
                Writes++;
                RequestIds.Add(request.Headers.GetValues("Idempotency-Key").Single());
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                LastContact = body.RootElement.GetProperty("contactId").GetString();
                LastService = body.RootElement.GetProperty("serviceId").GetGuid();
                if (BreakOnce) { BreakOnce = false; throw new HttpRequestException("Interrupción simulada."); }
                return Json(new { ticket, reused = true });
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/99", StringComparison.Ordinal)) return new(HttpStatusCode.NotFound);
            if (request.RequestUri.AbsolutePath.EndsWith("/8", StringComparison.Ordinal))
                return Json(new { ticket, messages = new[] { new { id = 1, authorName = "Contacto", body = "Consulta pública" } } });
            return Json(new { tickets = new[] { ticket }, pagination = new { page = 1, pageSize = 12, total = 1, totalPages = 1 } });
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
