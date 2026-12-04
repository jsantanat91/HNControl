using System.Net;
using System.Text;
using System.Text.Json;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

internal static class ZohoEstimateDeliveryTests
{
    private const string ClientRfc = "ABC010101AB1";
    private const string OtherRfc = "XYZ010101AB2";

    public static async Task RunAsync(Action<bool, string> check)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var client = new Client { ClientCode = "HN-0001", Name = "Cuenta de prueba", Rfc = ClientRfc.ToLowerInvariant(),
            ContactName = "Ana", Email = "ana@cliente.test", IsActive = true };
        var copy = new ClientContact { Name = "Compras", Email = "compras@cliente.test" };
        var wrongCopy = new ClientContact { Name = "Contabilidad", Email = "externo@cliente.test" };
        client.Contacts.AddRange([copy, wrongCopy]);
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        async Task<Guid> SurveyAsync()
        {
            var survey = new LevantamientoSurvey
            {
                ClientId = client.Id,
                Company = client.Name,
                ExternalId = Guid.NewGuid().ToString("N"),
                Status = LevantamientoSurveyStatus.Feasible,
                DecidedAt = DateTime.UtcNow
            };
            db.LevantamientoSurveys.Add(survey);
            await db.SaveChangesAsync();
            return survey.Id;
        }

        ZohoEstimateDraft Draft(params Guid[] copies) => new()
        {
            CustomerId = "101",
            Contacts = new() { CopyContactIds = copies.ToList() },
            Lines = [new() { Name = "Enlace dedicado", Quantity = 2, Rate = 1500m, ItemId = "402" },
                new() { Name = "Visita", Quantity = 1, Rate = 200m, TaxId = "303" }]
        };

        CancellationToken ct = default;
        using var fixture = new ZohoFixture();
        using var zoho = new ZohoBooksEstimates(fixture, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ZohoBooks:DataCenter"] = "com", ["ZohoBooks:OrganizationId"] = "14", ["ZohoBooks:ClientId"] = "test-id",
            ["ZohoBooks:ClientSecret"] = "test-secret", ["ZohoBooks:RefreshToken"] = "test-refresh"
        }).Build());
        var workflow = new SolutionProposalWorkflow(db, zoho);
        var first = await SurveyAsync();
        var parties = await workflow.ListZohoCustomersAsync(first, "", ct);
        check(parties is [{ Id: "101", Name: "Nombre comercial en Zoho", CurrencyCode: "MXN", Email: "cuenta@cliente.test" }]
            && fixture.ContactReads > 0,
            "Zoho: el RFC identifica la cuenta con otro nombre y rechaza la homónima con el mismo correo y otro RFC");
        var byId = await workflow.ListZohoCustomersAsync(first, "101", ct);
        check(byId is [{ Id: "101" }], "Zoho: la búsqueda por ID directo comprueba el RFC de la cuenta en el detalle");
        var wrongIdBlocked = false;
        try { await workflow.ListZohoCustomersAsync(first, "102", ct); }
        catch (InvalidOperationException ex) { wrongIdBlocked = ex.Message.Contains("RFC", StringComparison.OrdinalIgnoreCase); }
        check(wrongIdBlocked, "Zoho: escribir un ID directo tampoco permite elegir una cuenta con otro RFC");

        fixture.HasDuplicate = true;
        var duplicateMatches = await workflow.ListZohoCustomersAsync(first, "", ct);
        check(duplicateMatches.Select(x => x.Id).ToHashSet().SetEquals(["101", "103"]) && fixture.Creates == 0,
            "Zoho: cuando el RFC coincide con dos cuentas existentes, el formulario puede pedir selección explícita");
        fixture.HasDuplicate = false;

        var wrongAccount = Draft();
        wrongAccount.CustomerId = "102";
        var badRfc = await workflow.CreateAsync(first, wrongAccount, "vendedor", ct);
        check(badRfc is (null, not null) && fixture.Creates == 0,
            "Zoho: bloquea la cuenta enviada por el formulario cuando su RFC no coincide aunque compartan nombre y correo");

        foreach (var invalidRfc in new string?[] { null, "no-es-rfc", "XAXX010101000", "XEXX010101000" })
        {
            client.Rfc = invalidRfc;
            await db.SaveChangesAsync(ct);
            var readsBefore = fixture.ContactReads;
            var result = await workflow.CreateAsync(first, Draft(), "vendedor", ct);
            check(result is (null, not null) && fixture.Creates == 0 && fixture.ContactReads == readsBefore,
                $"Zoho: se requiere un RFC identificable antes de crear estimación ({invalidRfc ?? "sin RFC"})");
        }
        client.Rfc = ClientRfc;
        await db.SaveChangesAsync(ct);

        var foreignCopy = await workflow.CreateAsync(first, Draft(wrongCopy.Id), "vendedor", ct);
        check(foreignCopy is (null, not null) && fixture.Creates == 0,
            "Zoho: rechaza contactos que no pertenecen a la cuenta seleccionada antes de crear el borrador");

        var (id, error) = await workflow.CreateAsync(first, Draft(copy.Id), "vendedor", ct);
        if (!id.HasValue || error != null) throw new InvalidOperationException(error ?? "No se creó el expediente de prueba.");
        var p = await db.SolutionProposals.FindAsync([id.Value], ct);
        using var payload = JsonDocument.Parse(fixture.CreatePayload);
        var createdData = payload.RootElement;
        var lines = createdData.GetProperty("line_items");
        check(p!.HasZohoEstimate && p.PdfBytes?.Length > 0 && p.ClientId == client.Id && p.ZohoStatus == "draft"
            && createdData.GetProperty("customer_id").GetString() == "101" && createdData.GetProperty("currency_id").GetString() == "8"
            && createdData.GetProperty("reference_number").GetString() == p.ZohoDraftReference
            && lines[0].GetProperty("item_id").GetString() == "402" && !lines[0].TryGetProperty("tax_id", out _)
            && lines[1].GetProperty("tax_id").GetString() == "303" && fixture.CreateQuery.Contains("send=false"),
            "Zoho: crea borrador con cuenta, moneda, referencia, conceptos e impuesto explícito, luego descarga el PDF");
        check((await workflow.CreateAsync(first, Draft(), "vendedor", ct)).Id == id && fixture.Creates == 1,
            "Zoho: otra solicitud para la misma factibilidad recupera el expediente sin duplicar la estimación");

        var routes = await workflow.GetZohoRecipientsAsync(id.Value, ct);
        fixture.PrimaryTaxRegNo = OtherRfc;
        check(await workflow.SendAsync(id.Value, "vendedor", ct) != null && fixture.Emails == 0 && !p!.ZohoEmailAttemptedAt.HasValue,
            "Zoho: vuelve a comprobar el RFC antes del envío y lo bloquea si cambió");
        fixture.PrimaryTaxRegNo = ClientRfc;
        var sent = await workflow.SendAsync(id.Value, "vendedor", ct);
        using var email = JsonDocument.Parse(fixture.EmailPayload);
        check(routes?.Primary.Email == "ana@cliente.test" && routes.Copies.Single().Email == "compras@cliente.test"
            && sent == null && p.ZohoEmailSentAt.HasValue && p.ZohoStatus == "sent"
            && email.RootElement.GetProperty("to_mail_ids")[0].GetString() == "ana@cliente.test"
            && email.RootElement.GetProperty("cc_mail_ids")[0].GetString() == "compras@cliente.test",
            "Zoho: envía el PDF usando los mismos destinatarios confirmados del expediente");
        check(await workflow.SendAsync(id.Value, "vendedor", ct) != null && fixture.Emails == 1,
            "Zoho: un envío confirmado nunca vuelve a ejecutarse");

        var second = await SurveyAsync();
        fixture.PrimaryDiscoverable = false;
        var previousAccount = await workflow.ListZohoCustomersAsync(second, "", ct);
        check(previousAccount is [{ Id: "101" }],
            "Zoho: reutiliza el ID verificado de una propuesta anterior aunque el nombre de la cuenta ya no aparezca en la búsqueda");
        fixture.PrimaryDiscoverable = true;
        fixture.LoseCreateResponse = true;
        var pending = await workflow.CreateAsync(second, Draft(), "vendedor", ct);
        var pendingId = pending.Id!.Value;
        var unconfirmed = await db.SolutionProposals.FindAsync([pendingId], ct);
        check(!unconfirmed!.HasZohoEstimate && unconfirmed.ZohoStatus == "creating" && pending.Error != null
            && await workflow.VoidAsync(pendingId, "Intento duplicado", "vendedor", ct) != null
            && (await workflow.CreateAsync(second, Draft(), "vendedor", ct)).Id == pendingId && fixture.Creates == 2,
            "Zoho: tras perder la respuesta de alta el segundo intento no vuelve a enviar POST");
        var recovery = await workflow.SyncAsync(pendingId, ct);
        check(recovery == null && unconfirmed.HasZohoEstimate && unconfirmed.PdfBytes?.Length > 0
            && fixture.FindQuery.Contains($"reference_number={unconfirmed.ZohoDraftReference}"),
            "Zoho: sincronización reconcilia la estimación por referencia exacta y cliente original");

        fixture.LoseEmailResponse = true;
        check(await workflow.SendAsync(pendingId, "vendedor", ct) != null && unconfirmed.ZohoEmailAttemptedAt.HasValue
            && !unconfirmed.ZohoEmailSentAt.HasValue && fixture.Emails == 2
            && await workflow.VoidAsync(pendingId, "Intento duplicado", "vendedor", ct) != null,
            "Zoho: conserva el intento incierto de envío para bloquear duplicados");
        check(await workflow.SendAsync(pendingId, "vendedor", ct) != null && fixture.Emails == 2
            && await workflow.SyncAsync(pendingId, ct) == null && unconfirmed.ZohoStatus == "sent",
            "Zoho: reintento incierto se resuelve con lectura y sin otro correo");

        var third = await SurveyAsync();
        fixture.RejectCreate = true;
        var rejected = await workflow.CreateAsync(third, Draft(), "vendedor", ct);
        var retried = await workflow.CreateAsync(third, Draft(), "vendedor", ct);
        check(rejected is (null, not null) && await db.SolutionProposals.AnyAsync(x => x.SurveyId == third && x.VoidedAt.HasValue)
            && retried is (not null, null),
            "Zoho: un rechazo expreso queda auditado y permite corregir y crear el borrador");

        fixture.RejectEmail = true;
        var retryId = retried.Id!.Value;
        var rejectedEmail = await workflow.SendAsync(retryId, "vendedor", ct);
        var retryable = await db.SolutionProposals.FindAsync([retryId], ct);
        check(rejectedEmail != null && retryable?.ZohoEmailAttemptedAt == null
            && await workflow.SendAsync(retryId, "vendedor", ct) == null && fixture.Emails == 4,
            "Zoho: un rechazo explícito de correo permite reintentar después de corregir su causa");
        check(fixture.ContactWrites == 0 && await db.Clients.CountAsync(ct) == 1,
            "Zoho: el flujo completo reutiliza contactos existentes y nunca crea ni modifica clientes");
    }

    private sealed class ZohoFixture : HttpMessageHandler, IHttpClientFactory
    {
        private sealed record Estimate(string Id, string Reference, string Status);
        private readonly List<Estimate> _estimates = [];
        public int Creates { get; private set; }
        public int Emails { get; private set; }
        public bool LoseCreateResponse { get; set; }
        public bool LoseEmailResponse { get; set; }
        public bool RejectCreate { get; set; }
        public bool RejectEmail { get; set; }
        public string CreatePayload { get; private set; } = "";
        public string CreateQuery { get; private set; } = "";
        public string EmailPayload { get; private set; } = "";
        public int ContactReads { get; private set; }
        public int ContactWrites { get; private set; }
        public string PrimaryTaxRegNo { get; set; } = ClientRfc;
        public bool HasDuplicate { get; set; }
        public bool PrimaryDiscoverable { get; set; } = true;
        public string FindQuery { get; private set; } = "";

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            if (uri.Host == "accounts.zoho.com")
                return Json(new { access_token = "fixture-token", api_domain = "https://www.zohoapis.com", expires_in = 3600 });
            if (uri.Host != "www.zohoapis.com" || !uri.Query.Contains("organization_id=14") || request.Headers.Authorization?.Parameter != "fixture-token")
                throw new InvalidOperationException("Solicitud Zoho fuera del destino esperado.");

            if (path == "/books/v3/contacts" || path.StartsWith("/books/v3/contacts/", StringComparison.Ordinal))
            {
                if (request.Method != HttpMethod.Get)
                {
                    ContactWrites++;
                    throw new InvalidOperationException("El flujo intentó modificar contactos Zoho.");
                }
                if (path == "/books/v3/contacts")
                {
                    var candidates = new List<(string Id, string Name, string Email, string Notes)>
                    {
                        ("102", "Cuenta de prueba", "ana@cliente.test", OtherRfc)
                    };
                    if (PrimaryDiscoverable)
                        candidates.Add(("101", "Nombre comercial en Zoho", "cuenta@cliente.test", ClientRfc));
                    if (HasDuplicate)
                        candidates.Add(("103", "Segunda cuenta existente", "ana@cliente.test", ClientRfc));
                    var parameters = QueryHelpers.ParseQuery(uri.Query);
                    if (parameters.TryGetValue("search_text", out var term))
                        candidates.RemoveAll(x => !x.Name.Contains(term.ToString(), StringComparison.OrdinalIgnoreCase)
                            && !x.Notes.Contains(term.ToString(), StringComparison.OrdinalIgnoreCase));
                    if (parameters.TryGetValue("email_contains", out var email))
                        candidates.RemoveAll(x => !x.Email.Contains(email.ToString(), StringComparison.OrdinalIgnoreCase));
                    if (parameters.TryGetValue("page", out var page) && page != "1")
                        candidates.Clear();
                    var rows = candidates.Select(x => new
                    {
                        contact_id = x.Id, contact_name = x.Name, email = x.Email, contact_type = "customer", status = "active"
                    }).ToArray();
                    return Json(new { code = 0, contacts = rows, page_context = new { has_more_page = false } });
                }
                ContactReads++;
                return path switch
                {
                    "/books/v3/contacts/101" => Json(new { code = 0, contact = Customer("101", "Nombre comercial en Zoho", "cuenta@cliente.test", PrimaryTaxRegNo) }),
                    "/books/v3/contacts/102" => Json(new { code = 0, contact = Customer("102", "Cuenta de prueba", "ana@cliente.test", OtherRfc) }),
                    "/books/v3/contacts/103" when HasDuplicate => Json(new { code = 0, contact = Customer("103", "Segunda cuenta existente", "ana@cliente.test", ClientRfc) }),
                    _ => Json(new { code = 1002, message = "No encontrado" }, HttpStatusCode.NotFound)
                };
            }
            if (path == "/books/v3/estimates" && request.Method == HttpMethod.Get)
            {
                FindQuery = uri.Query;
                return Json(new { code = 0, estimates = _estimates.Where(e => uri.Query.Contains($"reference_number={e.Reference}")).Select(ToJson).ToArray() });
            }
            if (path == "/books/v3/estimates" && request.Method == HttpMethod.Post)
            {
                Creates++;
                CreateQuery = uri.Query;
                CreatePayload = await request.Content!.ReadAsStringAsync(ct);
                if (RejectCreate)
                {
                    RejectCreate = false;
                    return Json(new { code = 101, message = "Corrige el concepto." }, HttpStatusCode.BadRequest);
                }
                using var json = JsonDocument.Parse(CreatePayload);
                var estimate = new Estimate((201 + _estimates.Count).ToString(), json.RootElement.GetProperty("reference_number").GetString()!, "draft");
                _estimates.Add(estimate);
                if (LoseCreateResponse)
                {
                    LoseCreateResponse = false;
                    throw new HttpRequestException("Se perdió la respuesta de la estimación.");
                }
                return Json(new { code = 0, estimate = ToJson(estimate) });
            }
            if (path.StartsWith("/books/v3/estimates/"))
            {
                var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var found = _estimates.Single(x => x.Id == parts[3]);
                if (parts.Length == 5 && parts[4] == "email" && request.Method == HttpMethod.Post)
                {
                    Emails++;
                    EmailPayload = await request.Content!.ReadAsStringAsync(ct);
                    if (RejectEmail)
                    {
                        RejectEmail = false;
                        return Json(new { code = 102, message = "Configura la dirección del remitente." }, HttpStatusCode.BadRequest);
                    }
                    _estimates[_estimates.IndexOf(found)] = found with { Status = "sent" };
                    if (LoseEmailResponse)
                    {
                        LoseEmailResponse = false;
                        throw new HttpRequestException("Se perdió la respuesta después del envío.");
                    }
                    return Json(new { code = 0, message = "Sent" });
                }
                if (uri.Query.Contains("accept=pdf"))
                    return new(HttpStatusCode.OK) { Content = new StringContent("%PDF-1.7 fixture", Encoding.ASCII, "application/pdf") };
                return Json(new { code = 0, estimate = ToJson(found) });
            }
            throw new InvalidOperationException("Ruta inesperada en la prueba de Zoho.");
        }

        private static object Customer(string id, string name, string email, string rfc) => new
        {
            contact_id = id, contact_name = name, email, status = "active",
            contact_type = "customer", tax_reg_no = rfc, currency_id = "8", currency_code = "MXN",
            contact_persons = new[] { new { email = "ana@cliente.test" }, new { email = "compras@cliente.test" } }
        };

        private static object ToJson(Estimate estimate) => new
        {
            estimate_id = estimate.Id, estimate_number = "EST-" + estimate.Id, status = estimate.Status,
            customer_name = "Cuenta de prueba", customer_id = "101", reference_number = estimate.Reference
        };

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }
}
