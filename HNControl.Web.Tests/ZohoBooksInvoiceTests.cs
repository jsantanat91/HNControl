using System.Net;
using System.Text;
using HNControl.Web.Models;
using HNControl.Web.Pages.Billing;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;

internal static class ZohoBooksInvoiceTests
{
    private const string TestUuid = "453e4212-3c1b-494b-85f7-9976e76e57a1";
    private const string OtherUuid = "58676fd6-ea95-4a33-b911-d9520ec7ce8e";
    private const string InvoiceId = "9034000201";

    public static async Task RunAsync(Action<bool, string> check)
    {
        using var handler = new ZohoFixture();
        using var service = new ZohoBooksEstimates(new ClientFactory(handler), new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ZohoBooks:DataCenter"] = "com", ["ZohoBooks:OrganizationId"] = "12", ["ZohoBooks:ClientId"] = "fixture-client",
            ["ZohoBooks:ClientSecret"] = "fixture-secret", ["ZohoBooks:RefreshToken"] = "fixture-token"
        }).Build());
        var ct = CancellationToken.None;
        var rows = await service.ListInvoicesAsync("Fibra & telefonía", "partially_paid", new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 4), 2, ct);
        var listQuery = handler.Query!;
        check(rows.HasMore && rows.Rows.Single().Id == InvoiceId && rows.Rows.Single().Balance == 800m
            && listQuery["status"].ToString() == "partially_paid" && listQuery["search_text"].ToString() == "Fibra & telefonía"
            && listQuery["date_start"].ToString() == "2026-12-01" && listQuery["date_end"].ToString() == "2026-12-04"
            && listQuery["page"].ToString() == "2" && listQuery["organization_id"].ToString() == "12",
            "Facturación Zoho: lista paginada y filtros conservan los criterios en la organización");
        var invoice = await service.GetInvoiceAsync(InvoiceId, ct);
        check(invoice.Invoice.Status == "partially_paid" && invoice.FiscalUuid == Guid.Parse(TestUuid) && invoice.Payment == 360m
            && invoice.Lines.Single().Total == 1000m, "Facturación Zoho: detalle conserva el UUID, los conceptos y los importes de Zoho");
        var pdf = await service.DownloadInvoiceAsync(InvoiceId, false, ct);
        check(pdf.ContentType == "application/pdf" && pdf.Bytes.SequenceEqual("%PDF-fixture"u8.ToArray()),
            "Facturación Zoho: descarga el PDF original");
        var xml = await service.DownloadInvoiceAsync(InvoiceId, true, ct);
        check(xml.ContentType == "application/xml" && xml.FileName == "factura-F-1004.xml"
            && xml.Bytes.SequenceEqual(Encoding.UTF8.GetBytes(ZohoFixture.MakeXml(TestUuid)))
            && handler.XmlHosts.SequenceEqual(["www.zohoapis.com", "books.zoho.com"]),
            "Facturación Zoho: recupera el XML original desde el servicio oficial de México cuando el primero rechaza el formato");
        handler.ReturnedUuid = OtherUuid;
        try
        {
            await service.DownloadInvoiceAsync(InvoiceId, true, ct);
            check(false, "Debe validar el UUID del XML");
        }
        catch (InvalidOperationException)
        {
            check(true, "Facturación Zoho: rechaza XML correspondiente a otro UUID");
        }
        handler.Stamped = false;
        var before = handler.XmlHosts.Count;
        check((await service.GetInvoiceAsync(InvoiceId, ct)).FiscalUuid is null, "Facturación Zoho: borradores sin timbre no muestran UUID");
        try
        {
            await service.DownloadInvoiceAsync(InvoiceId, true, ct);
            check(false, "Debe requerir timbrado antes del XML");
        }
        catch (InvalidOperationException)
        {
            check(handler.XmlHosts.Count == before, "Facturación Zoho: no solicita XML de un borrador");
        }
        var denied = new DetailsModel(new OwnOnly(), service, null!, null!)
        {
            PageContext = new PageContext { HttpContext = new DefaultHttpContext() }
        };
        before = handler.TotalCalls;
        check(await denied.OnGetAsync(InvoiceId, ct) is ForbidResult
            && await denied.OnGetDownloadAsync(InvoiceId, "pdf", ct) is ForbidResult && before == handler.TotalCalls,
            "Facturación Zoho: los usuarios con permiso propio no consultan facturas ni documentos de toda la organización");
        await ZohoInvoiceDraftTests.RunAsync(check);
    }

    private sealed class OwnOnly : IActionAccessService
    {
        public Task<bool> HasActionAsync(System.Security.Claims.ClaimsPrincipal user, string actionKey) =>
            Task.FromResult(actionKey == AppActions.BillingViewOwn);
        public Task<HashSet<string>> GetAllowedActionsAsync(System.Security.Claims.ClaimsPrincipal user) =>
            Task.FromResult(new HashSet<string> { AppActions.BillingViewOwn });
    }

    private sealed class ClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class ZohoFixture : HttpMessageHandler
    {
        public Dictionary<string, Microsoft.Extensions.Primitives.StringValues>? Query { get; private set; }
        public List<string> XmlHosts { get; } = [];
        public bool Stamped { get; set; } = true;
        public string ReturnedUuid { get; set; } = TestUuid;
        public int TotalCalls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            TotalCalls++;
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/oauth/v2/token" && request.Method == HttpMethod.Post)
                return Reply("""{"access_token":"fixture-access","expires_in":3600,"api_domain":"https://www.zohoapis.com"}""");
            if (request.Method != HttpMethod.Get || request.Headers.Authorization?.Parameter != "fixture-access")
                throw new InvalidOperationException("La consulta de facturación intentó mutar un CFDI o usó una sesión incorrecta.");
            var query = QueryHelpers.ParseQuery(uri.Query);
            if (uri.AbsolutePath == "/books/v3/invoices")
            {
                Query = query;
                return Reply("""
                    {"code":0,"invoices":[{"invoice_id":9034000201,"invoice_number":"F-1004","customer_name":"Cliente prueba","status":"partially_paid",
                    "date":"2026-12-01","due_date":"2026-12-03","currency_code":"MXN","total":1160,"balance":800}],"page_context":{"has_more_page":true}}
                    """);
            }
            if (!uri.AbsolutePath.EndsWith($"/invoices/{InvoiceId}", StringComparison.Ordinal))
                throw new InvalidOperationException("Ruta inesperada en la prueba de Zoho Books.");
            query.TryGetValue("accept", out var accept);
            if (accept == "pdf") return Reply("%PDF-fixture", "application/pdf");
            if (accept == "xml")
            {
                XmlHosts.Add(uri.Host);
                if (uri.Host == "www.zohoapis.com") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.UnsupportedMediaType));
                if (uri.Host == "books.zoho.com") return Reply(MakeXml(ReturnedUuid), "application/xml");
                throw new InvalidOperationException("Host inesperado para el CFDI.");
            }
            return Reply($$$"""
                {"code":0,"invoice":{"invoice_id":"{{{InvoiceId}}}","invoice_number":"F-1004","customer_name":"Cliente prueba",
                "status":"{{{(Stamped ? "partially_paid" : "draft")}}}","date":"2026-12-01","due_date":"2026-12-03","currency_code":"MXN",
                "total":1160,"balance":800,"payment_made":360,"einvoice_details":{"status":"{{{(Stamped ? "pushed" : "draft")}}}","uuid":"{{{TestUuid}}}"},
                "line_items":[{"name":"Internet","quantity":2,"rate":500,"item_total":1000}]}}
                """);
        }

        public static string MakeXml(string uuid) => $"""
            <cfdi:Comprobante xmlns:cfdi="http://www.sat.gob.mx/cfd/4" xmlns:tfd="http://www.sat.gob.mx/TimbreFiscalDigital">
              <cfdi:Complemento><tfd:TimbreFiscalDigital UUID="{uuid}" /></cfdi:Complemento>
            </cfdi:Comprobante>
            """;

        private static Task<HttpResponseMessage> Reply(string body, string contentType = "application/json") =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, contentType) });
    }
}
