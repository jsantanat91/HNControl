using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Pages.Sales;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Caching.Memory;
using BillingIndexModel = HNControl.Web.Pages.Billing.IndexModel;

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
        Task<(Guid? Id, string? Error)> CreateForSurveyAsync(Guid surveyId, ZohoEstimateDraft draft) =>
            workflow.CreateAsync(client.Id, surveyId, Guid.NewGuid(), draft, "vendedor", ct);
        var parties = await workflow.ListZohoCustomersAsync(client.Id, "", ct);
        check(parties is [{ Id: "101", Name: "Nombre comercial en Zoho", CurrencyCode: "MXN", Email: "cuenta@cliente.test" }]
            && fixture.ContactReads > 0,
            "Zoho: el RFC identifica la cuenta con otro nombre y rechaza la homónima con el mismo correo y otro RFC");
        var byId = await workflow.ListZohoCustomersAsync(client.Id, "101", ct);
        check(byId is [{ Id: "101" }], "Zoho: la búsqueda por ID directo comprueba el RFC de la cuenta en el detalle");
        var wrongIdBlocked = false;
        try { await workflow.ListZohoCustomersAsync(client.Id, "102", ct); }
        catch (InvalidOperationException ex) { wrongIdBlocked = ex.Message.Contains("RFC", StringComparison.OrdinalIgnoreCase); }
        check(wrongIdBlocked, "Zoho: escribir un ID directo tampoco permite elegir una cuenta con otro RFC");

        fixture.HasDuplicate = true;
        var duplicateMatches = await workflow.ListZohoCustomersAsync(client.Id, "", ct);
        check(duplicateMatches.Select(x => x.Id).ToHashSet().SetEquals(["101", "103"]) && fixture.Creates == 0,
            "Zoho: cuando el RFC coincide con dos cuentas existentes, el formulario puede pedir selección explícita");
        fixture.HasDuplicate = false;

        var wrongAccount = Draft();
        wrongAccount.CustomerId = "102";
        var badRfc = await CreateForSurveyAsync(first, wrongAccount);
        check(badRfc is (null, not null) && fixture.Creates == 0,
            "Zoho: bloquea la cuenta enviada por el formulario cuando su RFC no coincide aunque compartan nombre y correo");

        foreach (var invalidRfc in new string?[] { null, "no-es-rfc", "XAXX010101000", "XEXX010101000" })
        {
            client.Rfc = invalidRfc;
            await db.SaveChangesAsync(ct);
            var readsBefore = fixture.ContactReads;
            var result = await CreateForSurveyAsync(first, Draft());
            check(result is (null, not null) && fixture.Creates == 0 && fixture.ContactReads == readsBefore,
                $"Zoho: sin RFC propio ni vínculo individual verificado no se crea la estimación ({invalidRfc ?? "sin RFC"})");
        }
        client.Rfc = ClientRfc;
        await db.SaveChangesAsync(ct);

        var foreignCopy = await CreateForSurveyAsync(first, Draft(wrongCopy.Id));
        check(foreignCopy is (null, not null) && fixture.Creates == 0,
            "Zoho: rechaza contactos que no pertenecen a la cuenta seleccionada antes de crear el borrador");

        var (id, error) = await CreateForSurveyAsync(first, Draft(copy.Id));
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
        check((await CreateForSurveyAsync(first, Draft())).Id == id && fixture.Creates == 1,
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
        var previousAccount = await workflow.ListZohoCustomersAsync(client.Id, "", ct);
        check(previousAccount is [{ Id: "101" }],
            "Zoho: reutiliza el ID verificado de una propuesta anterior aunque el nombre de la cuenta ya no aparezca en la búsqueda");
        fixture.PrimaryDiscoverable = true;
        fixture.LoseCreateResponse = true;
        var pending = await CreateForSurveyAsync(second, Draft());
        var pendingId = pending.Id!.Value;
        var unconfirmed = await db.SolutionProposals.FindAsync([pendingId], ct);
        check(!unconfirmed!.HasZohoEstimate && unconfirmed.ZohoStatus == "creating" && pending.Error != null
            && await workflow.VoidAsync(pendingId, "Intento duplicado", "vendedor", ct) != null
            && (await CreateForSurveyAsync(second, Draft())).Id == pendingId && fixture.Creates == 2,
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
        var rejected = await CreateForSurveyAsync(third, Draft());
        var retried = await CreateForSurveyAsync(third, Draft());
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
        var originalCreates = fixture.Creates;
        var requestId = Guid.NewGuid();
        var standalone = await workflow.CreateAsync(client.Id, null, requestId, Draft(copy.Id), "vendedor", ct);
        var duplicateRequest = await workflow.CreateAsync(client.Id, null, requestId, Draft(), "vendedor", ct);
        var reusedByOther = await workflow.CreateAsync(client.Id, null, requestId, Draft(), "otro", ct);
        var storedDirect = await db.SolutionProposals.FindAsync([requestId], ct);
        check(standalone == (requestId, null) && duplicateRequest == standalone && reusedByOther is (null, not null)
            && storedDirect is { SurveyId: null, HasZohoEstimate: true } && fixture.Creates == originalCreates + 1,
            "Zoho: una estimación directa usa el mismo RFC y repetir el formulario no crea otro borrador");

        var secondRequest = Guid.NewGuid();
        fixture.LoseCreateResponse = true;
        var uncertainDirect = await workflow.CreateAsync(client.Id, null, secondRequest, Draft(), "vendedor", ct);
        var retriedDirect = await workflow.CreateAsync(client.Id, null, secondRequest, Draft(), "vendedor", ct);
        var catalog = await zoho.ListEstimatesAsync("EST", "draft", new DateOnly(2026, 12, 1), null, 2, "101", ct);
        var fromCatalog = catalog.Rows.Single(x => x.Reference == $"HN-{secondRequest:N}");
        var recoveredByLink = await workflow.LinkAsync(client.Id, null, fromCatalog.Id, "vendedor", ct);
        var query = QueryHelpers.ParseQuery(fixture.FindQuery);
        check(uncertainDirect is (not null, not null) && retriedDirect is (not null, not null)
            && catalog.HasMore && fromCatalog is { CustomerId: "101", Currency: "MXN", Total: 3200m }
            && query.ContainsKey("reference_number") && recoveredByLink == (secondRequest, null)
            && await db.SolutionProposals.CountAsync(x => x.ClientId == client.Id && x.SurveyId == null, ct) == 2
            && fixture.Creates == originalCreates + 2,
            "Zoho: el listado conserva los folios y vincular un alta incierta recupera su reserva en vez de duplicarla");
        check(fixture.ListQuery.Contains("page=2") && fixture.ListQuery.Contains("search_text=EST")
            && fixture.ListQuery.Contains("status=draft") && fixture.ListQuery.Contains("date_start=2026-12-01")
            && fixture.ListQuery.Contains("customer_id=101"),
            "Zoho: pagina y filtra estimaciones existentes usando sus campos oficiales");
        var externalId = fixture.AddExternalEstimate();
        fixture.PrimaryTaxRegNo = OtherRfc;
        var externalWrongRfc = await workflow.LinkAsync(client.Id, null, externalId, "vendedor", ct);
        fixture.PrimaryTaxRegNo = ClientRfc;
        var external = await workflow.LinkAsync(client.Id, null, externalId, "vendedor", ct);
        var repeatedLink = await workflow.LinkAsync(client.Id, null, externalId, "vendedor", ct);
        check(externalWrongRfc is (null, not null) && external is (not null, null) && repeatedLink == external
            && await db.SolutionProposals.AnyAsync(x => x.Id == external.Id && x.ClientId == client.Id && x.SurveyId == null, ct),
            "Zoho: importa una estimación existente a un expediente sin factibilidad solo si su RFC coincide");
        check((await workflow.CreateAsync(Guid.NewGuid(), first, Guid.NewGuid(), Draft(), "vendedor", ct)) is (null, not null),
            "Zoho: una estimación que selecciona factibilidad verifica que pertenezca al cliente indicado");
        check(fixture.ContactWrites == 0 && await db.Clients.CountAsync(ct) == 1,
            "Zoho: el flujo completo reutiliza contactos existentes y nunca crea ni modifica clientes");
        await VerifyClientLinksAsync(db, fixture, zoho, client, externalId, external.Id!.Value, check, ct);
        await VerifyPreliminaryEstimatesAsync(db, fixture, zoho, check, ct);
    }

    private static async Task VerifyPreliminaryEstimatesAsync(ApplicationDbContext db, ZohoFixture fixture,
        ZohoBooksEstimates zoho, Action<bool, string> check, CancellationToken ct)
    {
        var client = new Client
        {
            ClientCode = "HN-0040", Name = "Prospecto individual de prueba", ContactName = "Cliente de prueba",
            Email = fixture.PreliminaryEmail, Type = ClientType.Fisica, Rfc = "XEXX010101000", IsActive = true
        };
        db.Clients.Add(client);
        await db.SaveChangesAsync(ct);
        var clientSync = new ZohoClientContactSync(db, new Actions(), zoho);
        var workflow = new SolutionProposalWorkflow(db, zoho, clientSync);
        var draft = new ZohoEstimateDraft { CustomerId = "107", Lines = [new() { Name = "Acceso preliminar", Rate = 80m }] };
        Task<(Guid? Id, string? Error)> CreateAsync() => workflow.CreateAsync(client.Id, null, Guid.NewGuid(), draft, "vendedor", ct);

        var creates = fixture.Creates;
        var reads = fixture.ContactReads;
        check(await CreateAsync() is (null, not null) && fixture.Creates == creates && fixture.ContactReads == reads,
            "Estimación preliminar: un RFC genérico sin vínculo maestro nunca selecciona otro contacto");
        var marker = $"HN-{client.Id:N}";
        db.Add(new ZohoClientBinding
        {
            ClientId = client.Id, ContactId = "107", Marker = marker, IsProvisional = true,
            OrganizationId = "14", DataCenter = "com", UpdatedAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
        fixture.PreliminaryName = $"{client.Name} [{marker}]";
        fixture.PreliminaryRfc = "XEXX010101000";
        fixture.PreliminaryTaxTreatment = "non_mexico";
        check((await workflow.ListZohoCustomersAsync(client.Id, "102", ct)) is [{ Id: "107" }],
            "Estimación preliminar: preselecciona sólo la cuenta individual de la organización configurada");

        draft.CustomerId = "102";
        check(await CreateAsync() is (null, not null) && fixture.Creates == creates,
            "Estimación preliminar: cambiar el ID enviado por el formulario no elige otra cuenta");
        draft.CustomerId = "107";
        var linkedName = fixture.PreliminaryName;
        fixture.PreliminaryName = $"Público en general [{marker}]";
        check(await CreateAsync() is (null, not null) && fixture.Creates == creates,
            "Estimación preliminar: rechaza Público en general aunque tenga el mismo identificador de cliente");
        fixture.PreliminaryName = linkedName;

        var alien = fixture.AddExternalEstimate("803", "102");
        var pdfReads = fixture.PdfReads;
        check(await workflow.LinkAsync(client.Id, null, alien, "vendedor", ct) is (null, not null) && fixture.PdfReads == pdfReads,
            "Estimación preliminar: verifica la cuenta de una estimación existente antes de recuperar su PDF");
        var external = fixture.AddExternalEstimate("804", "107");
        var import = await workflow.LinkAsync(client.Id, null, external, "vendedor", ct);
        check(import is (not null, null) && await db.SolutionProposals.AnyAsync(x => x.Id == import.Id && x.IsPreliminary, ct),
            "Estimación preliminar: permite importar la estimación del vínculo individual y marca su condición");

        client.Rfc = null;
        await db.SaveChangesAsync(ct);
        fixture.PreliminaryRfc = "XAXX010101000";
        fixture.PreliminaryTaxTreatment = "home_country_mexico";
        var created = await CreateAsync();
        var proposal = created.Id.HasValue ? await db.SolutionProposals.FindAsync([created.Id.Value], ct) : null;
        check(created.Error == null && proposal is { IsPreliminary: true, ZohoCustomerId: "107", HasZohoEstimate: true }
            && fixture.Creates == creates + 1, "Estimación preliminar: crea el borrador en la cuenta individual incluso si el RFC está vacío");
        if (proposal is null) throw new InvalidOperationException(created.Error ?? "Falta estimación preliminar de prueba.");

        var emails = fixture.Emails;
        fixture.PreliminaryEmail = "nuevo@individual.test";
        check(await workflow.SendAsync(proposal.Id, "vendedor", ct) != null && fixture.Emails == emails,
            "Estimación preliminar: bloquea el envío cuando el destinatario ya no pertenece al contacto de Zoho");
        fixture.PreliminaryEmail = client.Email!;
        fixture.PreliminaryName = "Contacto individual sin la referencia de Control";
        check(await workflow.SendAsync(proposal.Id, "vendedor", ct) != null && fixture.Emails == emails
            && await workflow.SyncAsync(proposal.Id, ct) != null
            && await workflow.LinkAsync(client.Id, null, external, "vendedor", ct) is (null, not null),
            "Estimación preliminar: pérdida del marcador impide enviar, sincronizar y volver a verificar el expediente");
        fixture.PreliminaryName = linkedName;
        check(await workflow.SendAsync(proposal.Id, "vendedor", ct) == null && fixture.Emails == emails + 1,
            "Estimación preliminar: confirma el envío sólo al destinatario registrado en Control y Zoho");

        const string ownRfc = "DOC010101AX1";
        var fiscal = new Client { ClientCode = "HN-0041", Name = "Razón registrada en Control", Rfc = ownRfc, IsActive = true };
        db.Clients.Add(fiscal);
        db.AddRange(
            new ZohoClientBinding { ClientId = fiscal.Id, OrganizationId = "14", DataCenter = "com", ContactId = "108", UpdatedAt = DateTime.UtcNow },
            new ZohoClientBinding { ClientId = fiscal.Id, OrganizationId = "19", DataCenter = "com", ContactId = "109", UpdatedAt = DateTime.UtcNow });
        fixture.AdditionalContacts["108"] = ("Nombre diferente en Zoho", ownRfc);
        fixture.AdditionalContacts["109"] = ("Organización ajena", ownRfc);
        await db.SaveChangesAsync(ct);
        check((await workflow.ListZohoCustomersAsync(fiscal.Id, null, ct)) is [{ Id: "108" }],
            "Estimación fiscal: ofrece el vínculo guardado de la organización vigente aunque no coincida su nombre comercial");
    }

    private static async Task VerifyClientLinksAsync(ApplicationDbContext db, ZohoFixture fixture, ZohoBooksEstimates zoho,
        Client verified, string estimateId, Guid proposalId, Action<bool, string> check, CancellationToken ct)
    {
        const string duplicateRfc = "PQR010101AB4";
        var homonym = new Client { Name = "Nombre comercial en Zoho", ClientCode = "HN-0030", Rfc = "DEF010101AB3" };
        var nameOnly = new Client { Name = "Redes, Sierra & Peña", ClientCode = "HN-0031", OwnerUserId = "comercial" };
        db.Clients.AddRange(homonym, nameOnly,
            new Client { Name = "Dos compañías", ClientCode = "HN-0032" },
            new Client { Name = "Dos companias", ClientCode = "HN-0033" },
            new Client { Name = "RFC compartido", ClientCode = "HN-0034", Rfc = duplicateRfc },
            new Client { Name = "Otro cliente con el mismo RFC", ClientCode = "HN-0035", Rfc = duplicateRfc });
        await db.SaveChangesAsync(ct);
        fixture.AdditionalContacts["104"] = ("REDES SIERRA & PENA", "");
        fixture.AdditionalContacts["105"] = ("DOS COMPAÑÍAS", "");
        fixture.AdditionalContacts["106"] = ("RFC compartido", duplicateRfc);

        var admin = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, AppRoles.SuperAdmin)], "test"));
        var access = new Actions();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var links = new ZohoClientInvoiceLinks(db, access, zoho, cache);
        var ids = new[] { "101", "102", "104", "105", "106", "entrada-inválida" };
        var matched = await links.MatchAsync(admin, ids, ct);
        check(matched.TryGetValue("101", out var fiscal) && fiscal.Id == verified.Id && fiscal.RfcVerified,
            "Documentos Zoho: un RFC único prevalece sobre el nombre coincidente de otro cliente");
        check(matched.TryGetValue("104", out var probable) && probable.Id == nameOnly.Id && !probable.RfcVerified,
            "Documentos Zoho: nombre único admite acentos y puntuación para consultar, sin autorizar una mutación");
        check(!matched.ContainsKey("102") && !matched.ContainsKey("105") && !matched.ContainsKey("106"),
            "Documentos Zoho: rechaza RFC contradictorio, nombre ambiguo y RFC duplicado");

        var owner = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "comercial")], "test"));
        var limited = new ZohoClientInvoiceLinks(db, new Actions(AppActions.ClientsViewOwn), zoho, cache);
        var ownMatches = await limited.MatchAsync(owner, ids, ct);
        check(ownMatches.Keys.SequenceEqual(["104"]) && await limited.FindAccountsAsync(owner, verified.Id, "101", ct) is null,
            "Documentos Zoho: el permiso de cartera propia protege los enlaces a fichas ajenas");

        PageContext Context() => new() { HttpContext = new DefaultHttpContext { User = admin } };
        var billing = new BillingIndexModel(access, zoho, links) { PageContext = Context() };
        check(await billing.OnGetAsync(ct) is PageResult && billing.Invoices?.Rows.Count == 3
            && billing.ClientLinks.Count == 2 && billing.ClientLinks["101"].Id == verified.Id,
            "Facturación Zoho: el índice une los folios con sus fichas de Control y conserva visibles los documentos sin enlace");
        var scoped = new BillingIndexModel(access, zoho, links) { PageContext = Context(), AccountId = "101", ClientId = verified.Id };
        check(await scoped.OnGetAsync(ct) is PageResult && scoped.Invoices?.Rows.Count == 1
            && scoped.Invoices.Rows.Single().CustomerId == "101" && fixture.InvoiceListQuery.Contains("customer_id=101"),
            "Facturación Zoho: el filtro de una ficha valida la cuenta y conserva solo sus facturas");
        var forged = new BillingIndexModel(access, zoho, links) { PageContext = Context(), AccountId = "104", ClientId = verified.Id };
        check(await forged.OnGetAsync(ct) is PageResult && forged.Error != null && forged.Invoices == null,
            "Facturación Zoho: rechaza el ID de una cuenta ajena en una ficha de cliente");

        var catalog = new ZohoEstimatesModel(db, access, zoho, links) { PageContext = Context(), Status = "accepted" };
        var catalogResult = await catalog.OnGetAsync(ct);
        var estimate = catalog.Estimates?.Rows.SingleOrDefault(x => x.Id == estimateId);
        check(catalogResult is PageResult && catalog.CanCreateInvoice && estimate != null
            && catalog.Clients[estimate.CustomerId].RfcVerified && catalog.ProposalId(estimate) == proposalId,
            "Estimaciones Zoho: el catálogo enlaza el expediente existente y valida por RFC el cliente de la conversión");
    }

    private sealed class Actions(params string[] allowed) : IActionAccessService
    {
        public Task<HashSet<string>> GetAllowedActionsAsync(ClaimsPrincipal user) => Task.FromResult(allowed.ToHashSet());
        public Task<bool> HasActionAsync(ClaimsPrincipal user, string actionKey) => Task.FromResult(allowed.Contains(actionKey));
    }

    private sealed class ZohoFixture : HttpMessageHandler, IHttpClientFactory
    {
        private sealed record Estimate(string Id, string Reference, string Status, string CustomerId = "101");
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
        public int PdfReads { get; private set; }
        public string PrimaryTaxRegNo { get; set; } = ClientRfc;
        public string? PreliminaryName { get; set; }
        public string PreliminaryEmail { get; set; } = "cotiza@individual.test";
        public string PreliminaryRfc { get; set; } = "XAXX010101000";
        public string PreliminaryTaxTreatment { get; set; } = "home_country_mexico";
        public bool HasDuplicate { get; set; }
        public bool PrimaryDiscoverable { get; set; } = true;
        public string FindQuery { get; private set; } = "";
        public string ListQuery { get; private set; } = "";
        public string InvoiceListQuery { get; private set; } = "";
        public Dictionary<string, (string Name, string Rfc)> AdditionalContacts { get; } = [];

        public string AddExternalEstimate(string id = "802", string customerId = "101")
        {
            _estimates.Add(new Estimate(id, $"EXTERNA-{id}", "accepted", customerId));
            return id;
        }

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
                var id = path.Split('/')[^1];
                if (AdditionalContacts.TryGetValue(id, out var additional))
                    return Json(new { code = 0, contact = Customer(id, additional.Name, "", additional.Rfc) });
                return path switch
                {
                    "/books/v3/contacts/107" when PreliminaryName != null => Json(new { code = 0, contact = new
                    {
                        contact_id = "107", contact_name = PreliminaryName, email = PreliminaryEmail, status = "active",
                        contact_type = "customer", customer_sub_type = "individual", tax_treatment = PreliminaryTaxTreatment,
                        tax_reg_no = PreliminaryRfc, currency_id = "8", currency_code = "MXN"
                    } }),
                    "/books/v3/contacts/101" => Json(new { code = 0, contact = Customer("101", "Nombre comercial en Zoho", "cuenta@cliente.test", PrimaryTaxRegNo) }),
                    "/books/v3/contacts/102" => Json(new { code = 0, contact = Customer("102", "Cuenta de prueba", "ana@cliente.test", OtherRfc) }),
                    "/books/v3/contacts/103" when HasDuplicate => Json(new { code = 0, contact = Customer("103", "Segunda cuenta existente", "ana@cliente.test", ClientRfc) }),
                    _ => Json(new { code = 1002, message = "No encontrado" }, HttpStatusCode.NotFound)
                };
            }
            if (path == "/books/v3/invoices" && request.Method == HttpMethod.Get)
            {
                InvoiceListQuery = uri.Query;
                return Json(new { code = 0, invoices = new[] { Invoice("501", "101"), Invoice("502", "104"), Invoice("503", "105") } });
            }
            if (path == "/books/v3/estimates" && request.Method == HttpMethod.Get)
            {
                var parameters = QueryHelpers.ParseQuery(uri.Query);
                if (!parameters.TryGetValue("reference_number", out var reference))
                {
                    ListQuery = uri.Query;
                    return Json(new { code = 0, estimates = _estimates.Where(e => e.Status == parameters["status"]).Select(ToJson).ToArray(),
                        page_context = new { has_more_page = true } });
                }
                FindQuery = uri.Query;
                return Json(new { code = 0, estimates = _estimates.Where(e => e.Reference == reference).Select(ToJson).ToArray() });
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
                var estimate = new Estimate((201 + _estimates.Count).ToString(), json.RootElement.GetProperty("reference_number").GetString()!,
                    "draft", json.RootElement.GetProperty("customer_id").GetString()!);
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
                {
                    PdfReads++;
                    return new(HttpStatusCode.OK) { Content = new StringContent("%PDF-1.7 fixture", Encoding.ASCII, "application/pdf") };
                }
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
            customer_name = "Cuenta de prueba", customer_id = estimate.CustomerId, reference_number = estimate.Reference,
            date = "2026-12-04", expiry_date = "2026-12-24", currency_code = "MXN", total = 3200m
        };

        private static object Invoice(string id, string customerId) => new
        {
            invoice_id = id, invoice_number = $"F-{id}", customer_id = customerId, customer_name = "Nombre comercial",
            status = "sent", date = "2026-12-01", due_date = "2026-12-15", total = 2500m, currency_code = "MXN"
        };

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }
}
