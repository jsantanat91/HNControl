using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Pages.Billing;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

internal static class ZohoInvoiceDraftTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        await db.Database.ExecuteSqlRawAsync("""CREATE UNIQUE INDEX "PendingDraft" ON "ZohoInvoiceDraftOperations" ("OrganizationId", "DataCenter", "DraftKey") WHERE "Status" = 'submitted'""");
        var client = new Client { Name = "CLIENTE DE PRUEBA", Rfc = "CPR241107RV1", FiscalRegimeCode = "601", FiscalZipCode = "05700", CfdiUseCodeDefault = "G03" };
        db.Clients.Add(client);
        await db.SaveChangesAsync();

        using var fixture = new ZohoFixture();
        using var zoho = new ZohoBooksEstimates(new FixtureClientFactory(fixture), new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ZohoBooks:DataCenter"] = "com", ["ZohoBooks:OrganizationId"] = "12", ["ZohoBooks:ClientId"] = "fixture-client",
            ["ZohoBooks:ClientSecret"] = "fixture-secret", ["ZohoBooks:RefreshToken"] = "fixture-refresh"
        }).Build());
        var workflow = new ZohoInvoiceDraftWorkflow(db, zoho);
        var ct = CancellationToken.None;
        CreateModel Form(bool manage = true) => new(db, new BillingAccess(manage), workflow, zoho)
        {
            ClientId = client.Id,
            PageContext = new PageContext { HttpContext = new DefaultHttpContext() },
            TempData = new Microsoft.AspNetCore.Mvc.ViewFeatures.TempDataDictionary(new DefaultHttpContext(), new TestTempData()),
            OperationId = Guid.NewGuid(),
            Draft = new InvoiceCreationRequest
            {
                CustomerId = "201", IssueDate = new DateOnly(2026, 12, 5), CfdiUseCode = "G03",
                Lines = [new() { Name = "Internet empresarial", Rate = 500, Quantity = 2, SatProductCode = "81112100", SatUnitCode = "E48", TaxId = "208" }]
            }
        };

        var denied = Form(false);
        check(await denied.OnPostAsync(ct) is ForbidResult && fixture.PostCount == 0,
            "Factura directa: requiere gestión de facturación además de lectura");

        fixture.Rfc = "OTR241107RV1";
        check(await Form().OnPostAsync(ct) is PageResult && fixture.PostCount == 0,
            "Factura directa: bloquea cuentas de Zoho con RFC distinto");
        fixture.Rfc = client.Rfc;
        fixture.FiscalZip = "12345";
        check(await Form().OnPostAsync(ct) is PageResult && fixture.PostCount == 0,
            "Factura directa: compara los datos fiscales de la cuenta verificada");
        fixture.FiscalZip = client.FiscalZipCode;
        var unknownItem = Form();
        unknownItem.Draft.Lines[0].ItemId = "999";
        check(await unknownItem.OnPostAsync(ct) is PageResult && fixture.PostCount == 0,
            "Factura directa: una clave de catálogo inactiva no se puede publicar");

        var attempt = Form();
        fixture.AmbiguousPost = true;
        check(await attempt.OnPostAsync(ct) is RedirectToPageResult && fixture.PostCount == 1,
            "Factura directa: registra la operación antes de una respuesta ambigua");
        var operation = await db.ZohoInvoiceDraftOperations.AsNoTracking().SingleAsync();
        using var sent = JsonDocument.Parse(fixture.LastBody!);
        var body = sent.RootElement;
        check(operation.Status == ZohoInvoiceDraftOperation.Submitted && operation.InvoiceId == null
            && fixture.LastQuery!["send"].ToString() == "false" && body.GetProperty("send").ValueKind == JsonValueKind.False
            && body.GetProperty("reference_number").GetString() == operation.Reference && body.GetProperty("cfdi_usage").GetString() == "general_expense"
            && body.GetProperty("line_items")[0].GetProperty("sat_item_key_code").GetString() == "81112100"
            && body.GetProperty("line_items")[0].GetProperty("unitkey_code").GetString() == "E48"
            && !body.TryGetProperty("invoice_number", out _) && !body.TryGetProperty("cfdi_payment_method", out _),
            "Factura directa: conserva folio automático, uso CFDI y claves SAT en un borrador sin envío");

        check(await attempt.OnPostAsync(ct) is RedirectToPageResult && await Form().OnPostAsync(ct) is RedirectToPageResult && fixture.PostCount == 1,
            "Factura directa: enviar otra vez el mismo borrador pendiente no duplica la factura");
        check(await Form().OnPostReconcileAsync(operation.Id, ct) is RedirectToPageResult recovered
            && (string?)recovered.RouteValues!["invoiceId"] == "901" && fixture.PostCount == 1,
            "Factura directa: recupera la factura por referencia exacta y cliente verificado");

        fixture.AmbiguousPost = false;
        var preliminary = new SolutionProposal
        {
            ClientId = client.Id, ZohoOrganizationId = "12", ZohoDataCenter = "com",
            ZohoCustomerId = "201", ZohoEstimateId = "777", IsPreliminary = true, VoidedAt = DateTime.UtcNow
        };
        db.SolutionProposals.Add(preliminary);
        await db.SaveChangesAsync(ct);
        var preliminaryForm = Form();
        preliminaryForm.EstimateId = "777";
        check(await preliminaryForm.OnGetAsync(null, ct) is PageResult && !preliminaryForm.Ready
            && await preliminaryForm.OnPostAsync(ct) is PageResult && fixture.PostCount == 1,
            "Facturar estimación: bloquea un origen provisional incluso con RFC propio y propuesta archivada");
        preliminary.ZohoEstimateId = preliminary.ZohoDraftReference;
        fixture.EstimateReference = preliminary.ZohoDraftReference;
        await db.SaveChangesAsync(ct);
        check(await preliminaryForm.OnGetAsync(null, ct) is PageResult && !preliminaryForm.Ready,
            "Facturar estimación: reconoce un origen provisional pendiente de recuperar por referencia");
        fixture.EstimateReference = null;

        var fromEstimate = Form();
        fromEstimate.EstimateId = "777";
        check(await fromEstimate.OnGetAsync(null, ct) is PageResult && fromEstimate.Ready && fromEstimate.Draft.IncludesTax
            && fromEstimate.Draft.Lines.Single().Name == "Enlace de la estimación", "Facturar estimación: precarga conceptos y precios reales de Zoho");
        check(await fromEstimate.OnPostAsync(ct) is RedirectToPageResult { PageName: "./Details" } converted
            && (string?)converted.RouteValues!["invoiceId"] == "902" && fixture.PostCount == 2
            && await db.ZohoInvoiceDraftOperations.AsNoTracking().AnyAsync(x => x.EstimateId == "777"
                && x.InvoiceId == "902" && x.Status == ZohoInvoiceDraftOperation.Confirmed),
            "Facturar estimación: guarda el borrador con su origen aceptado");
        using var sentEstimate = JsonDocument.Parse(fixture.LastBody!);
        check(sentEstimate.RootElement.GetProperty("invoiced_estimate_id").GetString() == "777"
            && sentEstimate.RootElement.GetProperty("is_inclusive_tax").ValueKind == JsonValueKind.True
            && sentEstimate.RootElement.GetProperty("line_items")[0].GetProperty("item_id").GetString() == "556"
            && sentEstimate.RootElement.GetProperty("line_items")[0].GetProperty("rate").GetDecimal() == 1500
            && sentEstimate.RootElement.GetProperty("discount").GetDecimal() == 150
            && sentEstimate.RootElement.GetProperty("adjustment").GetDecimal() == -10
            && sentEstimate.RootElement.GetProperty("shipping_charge").GetDecimal() == 60
            && fromEstimate.InvoiceDraftWarning == null,
            "Facturar estimación: el payload de Zoho enlaza el ID de origen y conserva el importe pactado");
        var estimateInvoice = await db.ZohoInvoiceDraftOperations.AsNoTracking().SingleAsync(x => x.InvoiceId == "902");
        var differentAmount = new ZohoBooksEstimates.InvoiceSummary("902", "F-902", client.Name, "draft", "MXN", null, null, 2950, 2950);
        check(ZohoInvoiceDraftWorkflow.EstimateTotalMismatch(estimateInvoice, differentAmount),
            "Facturar estimación: detecta diferencias en el total confirmado por Zoho");

        client.BillingEmail = "cuentas@example.test";
        new ClientBillingProfile { LegalName = "RAZON FISCAL CONFIRMADA", Country = "México", PaymentDays = 15 }.Save(client);
        await db.SaveChangesAsync(ct);
        CreateModel WithProfile()
        {
            var form = Form();
            form.Draft.Notes = "Perfil fiscal actualizado";
            return form;
        }
        check(await WithProfile().OnPostAsync(ct) is PageResult && fixture.PostCount == 2,
            "Factura: requiere sincronizar el nombre y país fiscales editados antes de crear el borrador");
        fixture.FiscalName = "RAZON FISCAL CONFIRMADA";
        fixture.FiscalCountry = "Mexico";
        check(await WithProfile().OnPostAsync(ct) is PageResult && fixture.PostCount == 2,
            "Factura: espera un contacto verificable cuando el correo de facturación es distinto");
        fixture.BillingEmail = client.BillingEmail;
        check(await WithProfile().OnPostAsync(ct) is RedirectToPageResult && fixture.PostCount == 3,
            "Factura: acepta el nombre fiscal separado del nombre para mostrar");
        using var fiscalInvoice = JsonDocument.Parse(fixture.LastBody!);
        check(fiscalInvoice.RootElement.GetProperty("payment_terms").GetInt32() == 15
            && fiscalInvoice.RootElement.GetProperty("contact_persons")[0].GetString() == "345",
            "Factura: transmite el plazo de pago y el ID Zoho del correo fiscal");
    }

    private sealed class BillingAccess(bool manage) : IActionAccessService
    {
        public Task<bool> HasActionAsync(ClaimsPrincipal user, string actionKey) =>
            Task.FromResult(actionKey == AppActions.BillingViewAll || manage && actionKey == AppActions.BillingManage);

        public Task<HashSet<string>> GetAllowedActionsAsync(ClaimsPrincipal user) => Task.FromResult(manage
            ? new HashSet<string> { AppActions.BillingManage, AppActions.BillingViewAll } : [AppActions.BillingViewAll]);
    }

    private sealed class TestTempData : Microsoft.AspNetCore.Mvc.ViewFeatures.ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class FixtureClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class ZohoFixture : HttpMessageHandler
    {
        public string? Rfc { get; set; } = "CPR241107RV1";
        public string? FiscalZip { get; set; } = "05700";
        public string FiscalName { get; set; } = "CLIENTE DE PRUEBA";
        public string? FiscalCountry { get; set; }
        public string? BillingEmail { get; set; }
        public bool AmbiguousPost { get; set; }
        public string? EstimateReference { get; set; }
        public int PostCount { get; private set; }
        public string? LastBody { get; private set; }
        public Dictionary<string, Microsoft.Extensions.Primitives.StringValues>? LastQuery { get; private set; }
        private string? reference;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/oauth/v2/token" && request.Method == HttpMethod.Post)
                return Reply(new { access_token = "fixture", expires_in = 3600, api_domain = "https://www.zohoapis.com" });
            if (request.Method == HttpMethod.Post && uri.AbsolutePath == "/books/v3/invoices")
            {
                PostCount++;
                LastBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                LastQuery = QueryHelpers.ParseQuery(uri.Query);
                using var payload = JsonDocument.Parse(LastBody);
                reference = payload.RootElement.GetProperty("reference_number").GetString();
                if (AmbiguousPost) return Reply(new { code = 500 }, HttpStatusCode.BadGateway);
                return Reply(new { code = 0, invoice = Invoice("902", "201", reference) });
            }
            if (request.Method != HttpMethod.Get) throw new InvalidOperationException($"Unexpected request {request.Method} {uri.AbsolutePath}");
            if (uri.AbsolutePath == "/books/v3/contacts")
                return Reply(new { code = 0, contacts = new[] { new { contact_id = "201", contact_name = "CLIENTE DE PRUEBA" } } });
            if (uri.AbsolutePath == "/books/v3/contacts/201")
                return Reply(new
                {
                    code = 0, contact = new
                    {
                        contact_id = "201", contact_type = "customer", contact_name = "CLIENTE DE PRUEBA", status = "active", tax_reg_no = Rfc,
                        legal_name = FiscalName, tax_regime = "general_legal_person", tax_treatment = "home_country_mexico",
                        billing_address = new { zip = FiscalZip, country = FiscalCountry }, currency_id = "642", currency_code = "MXN",
                        contact_persons = BillingEmail == null ? [] : new[] { new { contact_person_id = "345", email = BillingEmail } }
                    }
                });
            if (uri.AbsolutePath == "/books/v3/settings/taxes")
                return Reply(new { code = 0, taxes = new[] { new { tax_id = "208", tax_name = "IVA", tax_percentage = 16 } } });
            if (uri.AbsolutePath == "/books/v3/items")
                return Reply(new { code = 0, items = Array.Empty<object>() });
            if (uri.AbsolutePath == "/books/v3/items/999")
                return Reply(new { code = 0, item = new { item_id = "999", status = "inactive" } });
            if (uri.AbsolutePath == "/books/v3/invoices")
            {
                if (reference == null || QueryHelpers.ParseQuery(uri.Query)["reference_number"].ToString() != reference)
                    throw new InvalidOperationException("La conciliación requiere filtrar la referencia exacta.");
                return Reply(new { code = 0, invoices = new[] { Invoice("900", "999", reference), Invoice("901", "201", reference) } });
            }
            if (uri.AbsolutePath == "/books/v3/estimates/777")
                return Reply(new
                {
                    code = 0, estimate = new
                    {
                        estimate_id = "777", estimate_number = "EST-777", reference_number = EstimateReference, customer_id = "201", status = "accepted", is_inclusive_tax = true,
                        currency_code = "MXN", total = 2900, discount_type = "entity_level", is_discount_before_tax = false,
                        discount = "5%", discount_amount = 150, shipping_charge = 60, adjustment = -10,
                        line_items = new[] { new { item_id = "556", name = "Enlace de la estimación", quantity = 2, rate = 1500, sat_item_key_code = "81112100", unitkey_code = "E48", tax_id = "208" } }
                    }
                });
            throw new InvalidOperationException($"Unexpected GET {uri.AbsolutePath}");
        }

        private static object Invoice(string id, string customer, string? reference) => new
        {
            invoice_id = id, invoice_number = $"F-{id}", status = "draft", reference_number = reference, customer_id = customer,
            total = 2900, currency_code = "MXN"
        };

        private static HttpResponseMessage Reply(object body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
        {
            Content = JsonContent.Create(body)
        };
    }
}
