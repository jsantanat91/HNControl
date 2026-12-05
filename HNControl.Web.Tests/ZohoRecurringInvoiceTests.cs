using System.Net;
using System.Security.Claims;
using System.Text;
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

internal static class ZohoRecurringInvoiceTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var client = new Client { Name = "CLIENTE PRUEBA", Rfc = "CPU231201NZ1", FiscalRegimeCode = "601", FiscalZipCode = "11300" };
        db.Clients.Add(client);
        await db.SaveChangesAsync();

        using var fixture = new Fixture();
        using var zoho = new ZohoBooksEstimates(new TestClientFactory(fixture), new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ZohoBooks:DataCenter"] = "com", ["ZohoBooks:OrganizationId"] = "12", ["ZohoBooks:ClientId"] = "test-id",
            ["ZohoBooks:ClientSecret"] = "test-secret", ["ZohoBooks:RefreshToken"] = "test-refresh"
        }).Build());
        var ct = CancellationToken.None;
        RecurringModel Form(bool manage = true) => new(db, new Access(manage), zoho)
        {
            PageContext = new PageContext { HttpContext = new DefaultHttpContext() }, InvoiceId = Fixture.InvoiceId
        };

        var denied = Form(manage: false);
        check(await denied.OnGetAsync(ct) is ForbidResult && await denied.OnPostAsync(ct) is ForbidResult && fixture.RequestCount == 0,
            "Recurrencia: requiere gestionar facturación además de poder verla");

        var imported = Form();
        await imported.OnGetAsync(ct);
        check(imported.Ready && imported.ClientId == client.Id && imported.CustomerId == Fixture.CustomerId
            && imported.Input.CfdiUse == "G03" && imported.Input.AllowPartialPayments == "true" && imported.Input.PaymentTerms == 14
            && imported.Input.Lines.Single().Rate == 999.50m && imported.Input.Lines.Single().TaxId == "603"
            && imported.Input.Recipient == "facturas@example.test", "Recurrencia: importa el cliente por RFC y precarga los datos reales de Zoho");

        fixture.Inclusive = true;
        var advanced = Form();
        await advanced.OnGetAsync(ct);
        check(!advanced.Ready && advanced.Error?.Contains("impuesto incluido") == true,
            "Recurrencia: no transforma una factura con impuestos incluidos en un perfil con importes distintos");
        fixture.Inclusive = false;

        var draft = imported.Input;
        var unconfirmed = Form();
        unconfirmed.ClientId = client.Id;
        unconfirmed.CustomerId = Fixture.CustomerId;
        unconfirmed.Input = draft;
        check(await unconfirmed.OnPostAsync(ct) is PageResult && fixture.CreateCount == 0,
            "Recurrencia: no programa sin confirmación explícita");

        draft.Confirm = true;
        fixture.TimeoutAfterAccepting = true;
        var submitted = (RedirectToPageResult)await unconfirmed.OnPostAsync(ct);
        var key = (string)submitted.RouteValues!["key"]!;
        var row = await db.ZohoRecurringInvoiceOperations.SingleAsync();
        using var posted = JsonDocument.Parse(fixture.PostBody!);
        var body = posted.RootElement;
        check(fixture.CreateCount == 1 && row.RecurringInvoiceId is null && row.RequestKey == key
            && body.GetProperty("recurrence_frequency").GetString() == "months" && body.GetProperty("repeat_every").GetInt32() == 1
            && body.GetProperty("line_items")[0].GetProperty("rate").GetDecimal() == 999.50m
            && body.GetProperty("contact_persons_associated")[0].GetProperty("contact_person_id").GetString() == "602"
            && !body.TryGetProperty("auto_send", out _) && !body.TryGetProperty("auto_bill", out _),
            "Recurrencia: programa cada mes, conserva el destinatario y reserva antes de una respuesta incierta");

        var retry = Form();
        retry.ClientId = client.Id;
        retry.CustomerId = Fixture.CustomerId;
        retry.Input = draft;
        check(await retry.OnPostAsync(ct) is RedirectToPageResult && fixture.CreateCount == 1,
            "Recurrencia: el reintento de la misma factura base no duplica el perfil");

        var recovered = Form();
        recovered.InvoiceId = null;
        recovered.Key = key;
        await recovered.OnGetAsync(ct);
        check(recovered.Profile?.Id == "701" && row.RecurringInvoiceId == "701" && fixture.CreateCount == 1,
            "Recurrencia: confirma el resultado incierto por el nombre exacto y el mismo cliente");

        fixture.SourceRecurring = true;
        var alreadyRecurring = Form();
        alreadyRecurring.InvoiceId = "605";
        await alreadyRecurring.OnGetAsync(ct);
        check(alreadyRecurring.Profile?.Id == "701" && !alreadyRecurring.Ready && fixture.CreateCount == 1,
            "Recurrencia: una factura generada por un perfil existente abre su perfil");
    }

    private sealed class Access(bool manage) : IActionAccessService
    {
        private HashSet<string> Allowed => manage ? [AppActions.BillingViewAll, AppActions.BillingManage] : [AppActions.BillingViewAll];
        public Task<bool> HasActionAsync(ClaimsPrincipal user, string action) => Task.FromResult(Allowed.Contains(action));
        public Task<HashSet<string>> GetAllowedActionsAsync(ClaimsPrincipal user) => Task.FromResult(Allowed);
    }

    private sealed class TestClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class Fixture : HttpMessageHandler
    {
        public const string CustomerId = "601";
        public const string InvoiceId = "604";
        public int CreateCount { get; private set; }
        public int RequestCount { get; private set; }
        public string? PostBody { get; private set; }
        public bool TimeoutAfterAccepting { get; set; }
        public bool Inclusive { get; set; }
        public bool SourceRecurring { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            RequestCount++;
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/oauth/v2/token")
                return Reply("""{"access_token":"test-access","expires_in":3600,"api_domain":"https://www.zohoapis.com"}""");
            var query = QueryHelpers.ParseQuery(uri.Query);
            if (query["organization_id"] != "12" || request.Headers.Authorization?.Parameter != "test-access")
                throw new InvalidOperationException("Organización o sesión inesperada.");
            switch (uri.AbsolutePath)
            {
                case "/books/v3/contacts/601":
                    return Reply("""
                        {"code":0,"contact":{"contact_id":"601","contact_type":"customer","contact_name":"Cliente de Zoho","legal_name":"CLIENTE PRUEBA",
                        "tax_reg_no":"CPU231201NZ1","tax_regime":"general_legal_person","tax_treatment":"home_country_mexico",
                        "status":"active","currency_id":"600","currency_code":"MXN","billing_address":{"zip":"11300"},
                        "contact_persons":[{"contact_person_id":"602","email":"facturas@example.test"}]}}
                        """);
                case "/books/v3/settings/taxes":
                    return Reply("""{"code":0,"taxes":[{"tax_id":"603","tax_name":"IVA","tax_percentage":16}]}""");
                case "/books/v3/invoices/604":
                case "/books/v3/invoices/605":
                    return Reply($$$"""
                        {"code":0,"invoice":{"invoice_id":"{{{uri.Segments[^1]}}}","invoice_number":"F-604","customer_id":"601","status":"sent",
                        "recurring_invoice_id":"{{{(SourceRecurring ? "701" : "")}}}","currency_code":"MXN","cfdi_usage":"general_expense","payment_terms":14,
                        "allow_partial_payments":true,"is_inclusive_tax":{{{(Inclusive ? "true" : "false")}}},
                        "line_items":[{"item_id":"606","name":"Internet","quantity":1,"rate":999.50,"sat_item_key_code":"81112100","unitkey_code":"E48","tax_id":"603"}],
                        "contact_persons_associated":[{"contact_person_email":"facturas@example.test"}]}}
                        """);
                case "/books/v3/recurringinvoices" when request.Method == HttpMethod.Post:
                    CreateCount++;
                    PostBody = await request.Content!.ReadAsStringAsync(ct);
                    if (TimeoutAfterAccepting) throw new HttpRequestException("Sin respuesta después de aceptar la solicitud");
                    return Reply($$"""{"code":0,"recurring_invoice":{{Profile()}}}""");
                case "/books/v3/recurringinvoices" when request.Method == HttpMethod.Get:
                    return Reply($$"""{"code":0,"recurring_invoices":[{"recurring_invoice_id":"702","customer_id":"999","recurrence_name":"otro"},{{Profile()}}]}""");
                case "/books/v3/recurringinvoices/701" when request.Method == HttpMethod.Get:
                    return Reply($$"""{"code":0,"recurring_invoice":{{Profile()}}}""");
                default:
                    throw new InvalidOperationException("Ruta de Zoho inesperada en la prueba.");
            }
        }

        private string Profile()
        {
            using var body = JsonDocument.Parse(PostBody!);
            var name = body.RootElement.GetProperty("recurrence_name").GetRawText();
            return $$"""{"recurring_invoice_id":"701","customer_id":"601","customer_name":"Cliente de Zoho","recurrence_name":{{name}},"status":"active"}""";
        }

        private static HttpResponseMessage Reply(string content) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };
    }
}
