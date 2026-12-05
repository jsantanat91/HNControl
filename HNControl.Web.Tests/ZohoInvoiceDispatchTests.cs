using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HNControl.Web.Data;
using HNControl.Web.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

internal static class ZohoInvoiceDispatchTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        using var fixture = new ZohoFixture();
        using var zoho = new ZohoBooksEstimates(fixture, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ZohoBooks:DataCenter"] = "com", ["ZohoBooks:OrganizationId"] = "12", ["ZohoBooks:ClientId"] = "fixture-client",
            ["ZohoBooks:ClientSecret"] = "fixture-secret", ["ZohoBooks:RefreshToken"] = "fixture-token"
        }).Build());
        var dispatch = new ZohoInvoiceDispatch(db, zoho);
        var ct = CancellationToken.None;

        var draft = await zoho.GetInvoiceAsync(ZohoFixture.Id, ct);
        check(ZohoInvoiceDispatch.CanStamp(draft) && !ZohoInvoiceDispatch.CanEmail(draft), "CFDI: timbrado disponible en borrador; envío requiere UUID");
        check(await RejectedAsync(() => dispatch.RequestAsync(ZohoFixture.Id, ZohoInvoiceDispatch.Stamp, "obsoleto", "empleado-test", ct))
            && fixture.StampCalls == 0, "CFDI: una factura modificada requiere confirmar de nuevo");

        fixture.StampResponseLost = true;
        check(await RejectedAsync(() => dispatch.RequestAsync(ZohoFixture.Id, ZohoInvoiceDispatch.Stamp, draft.ActionToken, "empleado-test", ct))
            && await RejectedAsync(() => dispatch.RequestAsync(ZohoFixture.Id, ZohoInvoiceDispatch.Stamp, draft.ActionToken, "empleado-test", ct))
            && fixture.StampCalls == 1 && (await dispatch.ReadActionsAsync(draft, ct)).Single().AcceptedAt is null,
            "CFDI: respuesta interrumpida no causa un segundo timbrado");

        fixture.StampConfirmed = true;
        var stamped = await zoho.GetInvoiceAsync(ZohoFixture.Id, ct);
        var preview = await zoho.GetInvoiceEmailPreviewAsync(stamped, ct);
        check(stamped.FiscalUuid.HasValue && !ZohoInvoiceDispatch.CanStamp(stamped) && preview.To.SequenceEqual(["facturas@example.test"]),
            "CFDI: UUID de Zoho deshabilita timbrar y habilita revisión del envío");
        fixture.Recipient = "otro@example.test";
        check(await RejectedAsync(() => dispatch.RequestAsync(ZohoFixture.Id, ZohoInvoiceDispatch.Email, preview.Confirmation, "empleado-test", ct))
            && fixture.EmailCalls == 0, "CFDI: un destinatario modificado invalida la confirmación anterior");
        preview = await zoho.GetInvoiceEmailPreviewAsync(stamped, ct);
        await dispatch.RequestAsync(ZohoFixture.Id, ZohoInvoiceDispatch.Email, preview.Confirmation, "empleado-test", ct);
        var sent = await zoho.GetInvoiceAsync(ZohoFixture.Id, ct);
        check(sent.WasEmailed && !ZohoInvoiceDispatch.CanEmail(sent) && fixture.PostedRecipient == "otro@example.test"
            && await RejectedAsync(() => dispatch.RequestAsync(ZohoFixture.Id, ZohoInvoiceDispatch.Email, preview.Confirmation, "empleado-test", ct))
            && fixture.EmailCalls == 1, "CFDI: envío a destinatario confirmado y sin reenvío tras confirmación Zoho");
    }

    private static async Task<bool> RejectedAsync(Func<Task> run)
    {
        try { await run(); return false; }
        catch (InvalidOperationException) { return true; }
    }

    private sealed class ZohoFixture : HttpMessageHandler, IHttpClientFactory
    {
        public const string Id = "9301";
        public string Recipient { get; set; } = "facturas@example.test";
        public string? PostedRecipient { get; private set; }
        public int StampCalls { get; private set; }
        public int EmailCalls { get; private set; }
        public bool StampConfirmed { get; set; }
        public bool StampResponseLost { get; set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/oauth/v2/token") return Response(new { access_token = "fixture", expires_in = 3600, api_domain = "https://www.zohoapis.com" });
            if (path == $"/books/v3/invoices/{Id}" && request.Method == HttpMethod.Get)
                return Response(new
                {
                    code = 0, invoice = new
                    {
                        invoice_id = Id, invoice_number = "F-3001", customer_id = "82", customer_name = "Demo",
                        status = "draft", currency_code = "MXN", total = 1160, cfdi_usage = "general_expense",
                        payment_form = "electronic_fund_transfer", is_emailed = EmailCalls > 0,
                        einvoice_details = new { status = StampConfirmed ? "pushed" : "not_pushed", uuid = StampConfirmed ? "453e4212-3c1b-494b-85f7-9976e76e57a1" : "" }
                    }
                });
            if (path == $"/books/v3/invoices/{Id}/einvoice/push" && request.Method == HttpMethod.Post)
            {
                StampCalls++;
                if (StampResponseLost) throw new HttpRequestException("Respuesta simulada interrumpida.");
                return Response(new { code = 0 });
            }
            if (path == $"/books/v3/invoices/{Id}/email" && request.Method == HttpMethod.Get)
                return Response(new { code = 0, data = new { entity_id = Id, to_mails_str = Recipient, subject = "Factura de prueba" } });
            if (path == $"/books/v3/invoices/{Id}/email" && request.Method == HttpMethod.Post)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                PostedRecipient = body.RootElement.GetProperty("to_mail_ids")[0].GetString();
                EmailCalls++;
                return Response(new { code = 0 });
            }
            throw new InvalidOperationException("Ruta inesperada en la simulación de Zoho Books.");
        }

        private static HttpResponseMessage Response(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
