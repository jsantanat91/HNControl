using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

internal static class ZohoContactSyncTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var ct = CancellationToken.None;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        var client = new Client
        {
            ClientCode = "HN-QA-01", Name = "EMPRESA DE PRUEBA", Rfc = "CPR241107RV1", FiscalRegimeCode = "601", FiscalZipCode = "05700",
            Email = "fiscal@example.test"
        };
        var draft = new Client { ClientCode = "HN-QA-02", Name = "NUEVO CONTACTO", Email = "preliminar@example.test" };
        db.Clients.AddRange(client, draft);
        await db.SaveChangesAsync(ct);
        using var fixture = new Fixture();
        using var zoho = new ZohoBooksEstimates(new FixtureFactory(fixture), new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ZohoBooks:OrganizationId"] = "12", ["ZohoBooks:ClientId"] = "fixture",
                ["ZohoBooks:ClientSecret"] = "test", ["ZohoBooks:RefreshToken"] = "refresh" }).Build());
        var service = new ZohoClientContactSync(db, new NoAccess(), zoho);
        ClaimsPrincipal Principal(string role) => new(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "usuario-qa"), new Claim(ClaimTypes.Role, role)
        }, "test"));
        var admin = Principal(AppRoles.Admin);
        async Task<bool> Rejected<T>(Func<Task> operation) where T : Exception
        {
            try { await operation(); return false; }
            catch (T) { return true; }
        }

        check(await Rejected<UnauthorizedAccessException>(() => service.PrepareAsync(Principal(AppRoles.Employee), client.Id, ct)) &&
            fixture.ContactCalls == 0, "El acceso sin permiso de sincronización se rechaza antes de contactar a Zoho.");
        fixture.Contacts["101"] = Fixture.Contact("101", "Cuenta de prueba", client.Rfc!, "Nombre anterior", "01000");
        fixture.Contacts["102"] = Fixture.Contact("102", "Duplicado por RFC", client.Rfc!, "Registro distinto", "01001");
        fixture.HideRfcFor = "102";
        check(await Rejected<InvalidOperationException>(() => service.PrepareAsync(admin, client.Id, ct)) && fixture.Updates == 0 &&
            fixture.ReadIds.Contains("102"), "Dos cuentas con el mismo RFC bloquean cambios aunque Zoho oculte el registro fiscal en el listado.");
        fixture.Contacts.Remove("102");
        fixture.Contacts["101"]["contact_name"] = "Público en general";
        check(await Rejected<InvalidOperationException>(() => service.PrepareAsync(admin, client.Id, ct)) && fixture.Updates == 0,
            "Público en general se protege incluso si la cuenta tiene un RFC propio por error.");
        fixture.Contacts["101"]["contact_name"] = "Cuenta de prueba";
        fixture.Organization = "988";
        check(await Rejected<InvalidOperationException>(() => service.PrepareAsync(admin, client.Id, ct)) && fixture.Updates == 0,
            "Se rechaza una respuesta emitida para otra organización.");
        fixture.Organization = "12";
        var preview = await service.PrepareAsync(admin, client.Id, ct);
        fixture.Contacts["101"]["last_modified_time"] = "cambio-antes-de-confirmar";
        check(await Rejected<InvalidOperationException>(() => service.ApplyAsync(admin, client.Id, preview.Signature, true, ct)) &&
            fixture.Updates == 0, "La confirmación exige revisar de nuevo un contacto que cambió.");
        preview = await service.PrepareAsync(admin, client.Id, ct);
        await service.ApplyAsync(admin, client.Id, preview.Signature, true, ct);
        using var update = JsonDocument.Parse(fixture.LastWrite!);
        var fiscal = update.RootElement;
        check(fixture.Updates == 1 && fixture.Creates == 0 && fiscal.GetProperty("legal_name").GetString() == client.Name &&
            fiscal.GetProperty("billing_address").GetProperty("zip").GetString() == client.FiscalZipCode &&
            fiscal.GetProperty("billing_address").GetProperty("address").GetString() == "Calle conservada" &&
            !fiscal.TryGetProperty("contact_persons", out _) && !fiscal.TryGetProperty("payment_terms", out _) &&
            (await db.Set<ZohoClientBinding>().AsNoTracking().SingleAsync(x => x.ClientId == client.Id, ct)).ContactId == "101",
            "El enlace fiscal reutiliza el contacto único y solo actualiza los campos autorizados conservando su domicilio desglosado.");

        fixture.Contacts["102"] = Fixture.Contact("102", "Otro cliente", "", "", "");
        fixture.Contacts["102"]["email"] = draft.Email;
        check(await Rejected<InvalidOperationException>(() => service.PrepareAsync(admin, draft.Id, ct)) && fixture.Creates == 0,
            "Una coincidencia de correo sin identidad fiscal segura frena la creación.");
        fixture.Contacts.Remove("102");
        fixture.LoseCreateResponse = true;
        fixture.BeforeCreate = async () => check(await db.Set<ZohoClientBinding>().AsNoTracking().AnyAsync(x => x.ClientId == draft.Id
            && x.ContactId == null && x.CreationAttemptedAt != null, ct), "La intención de alta queda en base antes del POST a Zoho.");
        preview = await service.PrepareAsync(admin, draft.Id, ct);
        check(preview is { Mode: "create", Provisional: true } &&
            await Rejected<InvalidOperationException>(() => service.ApplyAsync(admin, draft.Id, preview.Signature, true, ct)) &&
            fixture.Creates == 1, "Una respuesta perdida deja un intento preliminar recuperable.");
        using var newContact = JsonDocument.Parse(fixture.LastWrite!);
        var request = newContact.RootElement;
        check(request.GetProperty("tax_reg_no").GetString() == "XAXX010101000" &&
            request.GetProperty("contact_name").GetString()!.EndsWith($" [HN-{draft.Id:N}]", StringComparison.Ordinal) &&
            request.GetProperty("contact_persons")[0].GetProperty("enable_portal").ValueKind == JsonValueKind.False,
            "El contacto preliminar es individual, tiene referencia exclusiva y se crea sin invitación al portal.");
        preview = await service.PrepareAsync(admin, draft.Id, ct);
        check(preview is { Mode: "link", ContactId: "901" }, "El marcador verifica el mismo contacto tras perder la respuesta.");
        await service.ApplyAsync(admin, draft.Id, preview.Signature, true, ct);
        check(fixture.Creates == 1 && await db.Set<ZohoClientBinding>().AsNoTracking().AnyAsync(x => x.ClientId == draft.Id &&
            x.ContactId == "901" && x.IsProvisional, ct),
            "La recuperación vincula el mismo contacto preliminar sin otro POST.");
        draft.Rfc = "NUE241107SV2";
        draft.FiscalRegimeCode = "601";
        draft.FiscalZipCode = "05700";
        await db.SaveChangesAsync(ct);
        preview = await service.PrepareAsync(admin, draft.Id, ct);
        check(preview is { Mode: "upgrade", ContactId: "901" }, "La formalización propone datos fiscales sobre el mismo contacto individual.");
        await service.ApplyAsync(admin, draft.Id, preview.Signature, true, ct);
        check(fixture.Creates == 1 && fixture.Updates == 2 && fixture.Contacts["901"]["tax_reg_no"]!.GetValue<string>() == draft.Rfc &&
            await db.Set<ZohoClientBinding>().AsNoTracking().AnyAsync(x => x.ClientId == draft.Id && x.ContactId == "901" && !x.IsProvisional, ct) &&
            !fixture.RequestedOutsideContacts, "Actualizar un provisional mantiene el ID y no llama facturas, CFDI ni correo.");

        var account = fixture.Contacts["101"];
        account["contact_number"] = "HNI-C-DEMO";
        account["contact_persons"] = new JsonArray(
            new JsonObject { ["contact_person_id"] = "301", ["first_name"] = "Inicial", ["email"] = client.Email, ["is_primary_contact"] = true, ["enable_portal"] = true },
            new JsonObject { ["contact_person_id"] = "302", ["first_name"] = "Conservar", ["email"] = "otro@example.test" });
        client.FiscalAddress = "Calle fiscal 28";
        client.BillingEmail = "cuentas@example.test";
        client.Phone = "5512345678";
        var profile = new ClientBillingProfile
        {
            DisplayName = "Empresa comercial de prueba", LegalName = "EMPRESA LEGAL DE PRUEBA",
            FirstName = "Ana María", LastName = "Ríos Campo", Mobile = "5500001234",
            Street2 = "Interior 4", City = "Naucalpan", State = "Estado de México", Country = "México",
            TaxTreatment = "border_region_mexico", Language = "es", PaymentDays = 15
        };
        profile.Save(client);
        await db.SaveChangesAsync(ct);
        preview = await service.PrepareAsync(admin, client.Id, ct);
        check(preview is { Mode: "update", ContactId: "101", ContactNumber: "HNI-C-DEMO" }
            && preview.Changes.Any(x => x.Field == "Apellidos" && x.After == "Ríos Campo")
            && preview.Changes.Any(x => x.Field == "Ciudad fiscal" && x.After == "Naucalpan")
            && preview.Changes.Any(x => x.Field == "Contacto de facturación" && x.After == client.BillingEmail),
            "La revisión muestra el perfil fiscal y de contacto sobre el número de cliente existente.");
        await service.ApplyAsync(admin, client.Id, preview.Signature, true, ct);
        var syncedPeople = (JsonArray)account["contact_persons"]!;
        check(account["contact_name"]!.GetValue<string>() == profile.DisplayName
            && account["legal_name"]!.GetValue<string>() == profile.LegalName
            && account["tax_treatment"]!.GetValue<string>() == profile.TaxTreatment
            && account["billing_address"]!["address"]!.GetValue<string>() == client.FiscalAddress
            && account["billing_address"]!["street2"]!.GetValue<string>() == profile.Street2
            && account["billing_address"]!["state"]!.GetValue<string>() == profile.State
            && account["billing_address"]!["country"]!.GetValue<string>() == "Mexico"
            && account["payment_terms"]!.GetValue<int>() == 15
            && account["language_code"]!.GetValue<string>() == "es"
            && account["contact_number"]!.GetValue<string>() == "HNI-C-DEMO"
            && account["currency_id"]!.GetValue<string>() == "121",
            "Zoho recibe nombre de visualización, nombre fiscal, domicilio, idioma y plazo con la misma moneda y numeración.");
        check(syncedPeople.Count == 3 && syncedPeople[0]!["last_name"]!.GetValue<string>() == profile.LastName
            && syncedPeople[0]!["mobile"]!.GetValue<string>() == profile.Mobile
            && syncedPeople[0]!["enable_portal"]!.GetValue<bool>()
            && syncedPeople[1]!["first_name"]!.GetValue<string>() == "Conservar"
            && syncedPeople[2]!["email"]!.GetValue<string>() == client.BillingEmail
            && (await service.PrepareAsync(admin, client.Id, ct)).Mode == "link"
            && !fixture.RequestedOutsideContacts,
            "La actualización conserva contactos y acceso existentes y una segunda revisión no duplica el destinatario fiscal.");
    }

    private sealed class NoAccess : IActionAccessService
    {
        public Task<HashSet<string>> GetAllowedActionsAsync(ClaimsPrincipal user) => Task.FromResult(new HashSet<string>());
        public Task<bool> HasActionAsync(ClaimsPrincipal user, string actionKey) => Task.FromResult(false);
    }

    private sealed class FixtureFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Fixture : HttpMessageHandler
    {
        public Dictionary<string, JsonObject> Contacts { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ReadIds { get; } = new(StringComparer.Ordinal);
        public string Organization { get; set; } = "12";
        public string? HideRfcFor { get; set; }
        public int ContactCalls { get; private set; }
        public int Creates { get; private set; }
        public int Updates { get; private set; }
        public string? LastWrite { get; private set; }
        public bool LoseCreateResponse { get; set; }
        public bool RequestedOutsideContacts { get; private set; }
        public Func<Task>? BeforeCreate { get; set; }

        public static JsonObject Contact(string id, string name, string rfc, string legal, string postal) => new()
        {
            ["contact_id"] = id, ["contact_type"] = "customer", ["status"] = "active", ["contact_name"] = name,
            ["legal_name"] = legal, ["tax_reg_no"] = rfc, ["tax_treatment"] = "home_country_mexico", ["tax_regime"] = "general_legal_person",
            ["currency_id"] = "121", ["currency_code"] = "MXN", ["payment_terms"] = 30,
            ["billing_address"] = new JsonObject { ["zip"] = postal, ["address"] = "Calle conservada", ["city"] = "México" }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!;
            if (url.AbsolutePath == "/oauth/v2/token")
                return Reply(new { access_token = "fixture", expires_in = 3600, api_domain = "https://www.zohoapis.com" });
            if (!url.AbsolutePath.StartsWith("/books/v3/contacts", StringComparison.Ordinal) ||
                QueryHelpers.ParseQuery(url.Query)["organization_id"].ToString() != "12")
            {
                RequestedOutsideContacts = true;
                throw new InvalidOperationException("El flujo sólo admite contactos de la organización verificada.");
            }
            ContactCalls++;
            if (url.AbsolutePath == "/books/v3/contacts/contactpersons" && request.Method == HttpMethod.Post)
            {
                var person = (JsonObject)JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
                var parent = Contacts[person["contact_id"]!.GetValue<string>()];
                var people = (JsonArray)parent["contact_persons"]!;
                person["contact_person_id"] = "303";
                people.Add(person);
                return Reply(new { code = 0, contact_person = person });
            }
            if (url.AbsolutePath == "/books/v3/contacts/contactpersons/301" && request.Method == HttpMethod.Put)
            {
                var person = Contacts["101"]["contact_persons"]![0]!;
                var changes = (JsonObject)JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
                foreach (var item in changes) person[item.Key] = item.Value?.DeepClone();
                return Reply(new { code = 0, contact_person = person });
            }
            if (request.Method == HttpMethod.Get && url.AbsolutePath == "/books/v3/contacts")
            {
                var rows = Contacts.Select(pair =>
                {
                    var row = (JsonObject)pair.Value.DeepClone();
                    if (pair.Key == HideRfcFor) row.Remove("tax_reg_no");
                    return row;
                }).ToList();
                return Reply(new { code = 0, organization_id = Organization, contacts = rows, page_context = new { has_more_page = false } });
            }
            if (request.Method == HttpMethod.Post)
            {
                if (BeforeCreate != null) await BeforeCreate();
                Creates++;
                LastWrite = await request.Content!.ReadAsStringAsync(ct);
                var row = (JsonObject)JsonNode.Parse(LastWrite)!;
                row["status"] = "active";
                row["contact_id"] = "901";
                row["email"] = row["contact_persons"]?[0]?["email"]?.GetValue<string>();
                Contacts.Add("901", row);
                return LoseCreateResponse ? Reply(new { code = 500 }, HttpStatusCode.BadGateway)
                    : Reply(new { code = 0, contact = row });
            }
            var id = url.Segments.Last();
            if (request.Method == HttpMethod.Put)
            {
                Updates++;
                LastWrite = await request.Content!.ReadAsStringAsync(ct);
                foreach (var item in (JsonObject)JsonNode.Parse(LastWrite)!) Contacts[id][item.Key] = item.Value?.DeepClone();
                return Reply(new { code = 0, contact = Contacts[id] });
            }
            ReadIds.Add(id);
            return Reply(new { code = 0, organization_id = Organization, contact = Contacts[id] });
        }

        private static HttpResponseMessage Reply(object data, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(data) };
    }
}
