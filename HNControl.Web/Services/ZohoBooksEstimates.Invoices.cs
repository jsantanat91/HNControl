using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;

namespace HNControl.Web.Services;

public sealed partial class ZohoBooksEstimates
{
    private const int MaxInvoiceXmlBytes = 2 * 1024 * 1024;
    private static readonly XNamespace Cfdi = "http://www.sat.gob.mx/cfd/4";
    private static readonly XNamespace FiscalStamp = "http://www.sat.gob.mx/TimbreFiscalDigital";

    public static bool IsInvoiceStatusFilter(string? status) =>
        status is null or "" or "draft" or "sent" or "overdue" or "paid" or "unpaid" or "partially_paid" or "viewed" or "void";

    public async Task<InvoicePage> ListInvoicesAsync(string? search, string? status, DateOnly? start, DateOnly? end, int page,
        CancellationToken ct, string? customerId = null)
    {
        var settings = await RequireConnectionAsync(ct);
        search = search?.Trim();
        if (search is { Length: > 100 } || !IsInvoiceStatusFilter(status) || start > end || page < 1)
            throw new ArgumentException("Revisa los filtros de facturación.");

        var query = new Dictionary<string, string?>
        {
            ["page"] = page.ToString(CultureInfo.InvariantCulture),
            ["per_page"] = "25",
            ["sort_column"] = "date",
            ["sort_order"] = "D"
        };
        if (!string.IsNullOrEmpty(search)) query["search_text"] = search;
        if (!string.IsNullOrEmpty(status)) query["status"] = status;
        if (customerId is not null)
        {
            if (!ZohoBooksCredentials.IsNumericId(customerId)) throw new ArgumentException("La cuenta de Zoho Books no es válida.");
            query["customer_id"] = customerId;
        }
        if (start.HasValue) query["date_start"] = start.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (end.HasValue) query["date_end"] = end.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var root = await ReadZohoJsonAsync(settings, "invoices" + QueryString.Create(query), ct);
        if (!root.TryGetProperty("invoices", out var invoices) || invoices.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Zoho Books no devolvió el listado de facturas.");
        var items = invoices.EnumerateArray().Where(x => ZohoBooksCredentials.IsNumericId(ReadValue(x, "invoice_id")))
            .Select(ReadInvoiceSummary).Where(x => customerId is null || x.CustomerId == customerId).ToList();
        var hasMore = root.TryGetProperty("page_context", out var pagination) && pagination.ValueKind == JsonValueKind.Object
            && pagination.TryGetProperty("has_more_page", out var flag) && flag.ValueKind == JsonValueKind.True;
        return new InvoicePage(items, hasMore);
    }

    public async Task<InvoiceDetail> GetInvoiceAsync(string invoiceId, CancellationToken ct)
    {
        var settings = await RequireConnectionAsync(ct);
        return await ReadInvoiceAsync(settings, invoiceId, ct);
    }

    public async Task<InvoiceDownload> DownloadInvoiceAsync(string invoiceId, bool xml, CancellationToken ct)
    {
        var settings = await RequireConnectionAsync(ct);
        var invoice = await ReadInvoiceAsync(settings, invoiceId, ct);
        if (xml && invoice.FiscalUuid is null)
            throw new InvalidOperationException("Zoho Books aún no confirma el timbrado de esta factura.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var client = clients.CreateClient(ClientName);
        var format = xml ? "xml" : "pdf";
        var accept = xml ? "application/xml" : "application/pdf";
        var path = $"invoices/{invoiceId}?accept={format}";
        var endpoint = WriteEndpoint(settings, path);
        try
        {
            var bytes = xml
                ? await GetInvoiceXmlAsync(client, settings, endpoint, deadline.Token)
                : await GetInvoicePdfAsync(client, settings, endpoint, deadline.Token);
            if (xml ? !MatchesInvoiceStamp(bytes, invoice.FiscalUuid!.Value) : !bytes.AsSpan().StartsWith("%PDF-"u8))
                throw new InvalidOperationException(xml
                    ? "Zoho Books no entregó el XML fiscal original con el UUID de esta factura."
                    : "Zoho Books no entregó un PDF válido para esta factura.");

            var name = new string(invoice.Invoice.Number.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').Take(80).ToArray());
            return new InvoiceDownload(bytes, accept, $"factura-{(name.Length == 0 ? invoiceId : name)}.{format}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("Zoho Books tardó en entregar el archivo. Vuelve a intentar.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new InvalidOperationException("No se pudo descargar el archivo de Zoho Books. Vuelve a intentar.");
        }
    }

    private async Task<InvoiceDetail> ReadInvoiceAsync(ZohoBooksCredentials settings, string id, CancellationToken ct)
    {
        if (!ZohoBooksCredentials.IsNumericId(id)) throw new ArgumentException("El identificador de factura es inválido.");
        var root = await ReadZohoJsonAsync(settings, $"invoices/{id}", ct);
        if (!root.TryGetProperty("invoice", out var invoice) || ReadValue(invoice, "invoice_id") != id)
            throw new InvalidOperationException("Zoho Books no devolvió la factura solicitada.");
        var summary = ReadInvoiceSummary(invoice);
        Guid? fiscalUuid = null;
        invoice.TryGetProperty("einvoice_details", out var fiscal);
        var fiscalStatus = ReadValue(fiscal, "status").Trim().ToLowerInvariant();
        var rawUuid = ReadValue(fiscal, "uuid").Trim();
        if (summary.Status is not ("void" or "cancelled" or "canceled")
            && fiscalStatus == "pushed"
            && Guid.TryParseExact(rawUuid, "D", out var stamped) && stamped != Guid.Empty)
            fiscalUuid = stamped;

        var lines = invoice.TryGetProperty("line_items", out var lineItems) && lineItems.ValueKind == JsonValueKind.Array
            ? lineItems.EnumerateArray().Select(row => new InvoiceLine(ReadValue(row, "name"), ReadValue(row, "description"),
                InvoiceNumber(row, "quantity"), InvoiceNumber(row, "rate"), InvoiceNumber(row, "item_total"))).ToList()
            : [];
        return new InvoiceDetail(summary, ReadValue(invoice, "reference_number"), InvoiceNumber(invoice, "sub_total"),
            InvoiceNumber(invoice, "tax_total"), InvoiceNumber(invoice, "payment_made"), InvoiceNumber(invoice, "credits_applied"),
            InvoiceDate(invoice, "last_payment_date"), fiscalUuid, lines)
        {
            DataCenter = settings.DataCenter,
            Organization = settings.OrganizationId,
            FiscalStatus = fiscalStatus,
            FiscalUuidPresent = rawUuid.Length > 0,
            WasEmailed = ReadInvoiceFlag(invoice, "is_emailed") ?? summary.Status is "sent" or "viewed",
            CanBeEmailed = ReadInvoiceFlag(invoice, "can_send_in_mail") is not false,
            CfdiUse = ReadValue(invoice, "cfdi_usage"),
            PaymentForm = ReadValue(invoice, "payment_form"),
            ActionToken = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            {
                settings.OrganizationId, settings.DataCenter, summary, fiscalStatus, rawUuid, lines,
                modified = ReadValue(invoice, "last_modified_time"), paymentForm = ReadValue(invoice, "payment_form"),
                cfdiUse = ReadValue(invoice, "cfdi_usage")
            })))
        };
    }

    private static InvoiceSummary ReadInvoiceSummary(JsonElement invoice) => new(
        ReadValue(invoice, "invoice_id"), ReadValue(invoice, "invoice_number"), ReadValue(invoice, "customer_name"),
        ReadValue(invoice, "status").ToLowerInvariant(), ReadValue(invoice, "currency_code"),
        InvoiceDate(invoice, "date"), InvoiceDate(invoice, "due_date"),
        InvoiceNumber(invoice, "total"), InvoiceNumber(invoice, "balance"))
        { CustomerId = ReadValue(invoice, "customer_id") };

    private async Task<byte[]> GetInvoicePdfAsync(HttpClient client, ZohoBooksCredentials settings, Uri endpoint, CancellationToken ct)
    {
        using var response = await GetAsync(client, settings, endpoint, "application/pdf", ct);
        return await ReadLimitedAsync(response.Content, MaxPdfBytes, ct);
    }

    private async Task<byte[]> GetInvoiceXmlAsync(HttpClient client, ZohoBooksCredentials settings, Uri endpoint,
        CancellationToken ct)
    {
        using var result = await SendInvoiceXmlAsync(client, settings, endpoint, ct);
        if (result.IsSuccessStatusCode) return await ReadLimitedAsync(result.Content, MaxInvoiceXmlBytes, ct);
        if (settings.DataCenter == "com" && await RejectsXmlMediaTypeAsync(result, ct))
        {
            // The Mexican Zoho edition can serve the same original from its Books host.
            var uri = new Uri("https://books.zoho.com/api/v3/" + endpoint.AbsolutePath["/books/v3/".Length..] + endpoint.Query);
            using var alternate = await SendInvoiceXmlAsync(client, settings, uri, ct);
            if (alternate.IsSuccessStatusCode)
                return await ReadLimitedAsync(alternate.Content, MaxInvoiceXmlBytes, ct);
        }
        throw new InvalidOperationException("Zoho Books no proporcionó el XML fiscal para esta consulta.");
    }

    private async Task<HttpResponseMessage> SendInvoiceXmlAsync(HttpClient client, ZohoBooksCredentials settings, Uri endpoint,
        CancellationToken ct)
    {
        var token = await GetTokenAsync(client, settings, null, ct);
        var response = await SendGetAsync(client, endpoint, "application/xml", token, ct);
        if (response.StatusCode != HttpStatusCode.Unauthorized) return response;
        response.Dispose();
        return await SendGetAsync(client, endpoint, "application/xml", await GetTokenAsync(client, settings, token, ct), ct);
    }

    private static async Task<bool> RejectsXmlMediaTypeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode is HttpStatusCode.NotAcceptable or HttpStatusCode.UnsupportedMediaType) return true;
        if ((int)response.StatusCode is < 400 or >= 500
            || response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            return false;
        try
        {
            using var data = JsonDocument.Parse(await ReadLimitedAsync(response.Content, 16 * 1024, ct));
            var message = ReadValue(data.RootElement, "message");
            return message.Contains("media type", StringComparison.OrdinalIgnoreCase)
                || message.Contains("unsupported media", StringComparison.OrdinalIgnoreCase)
                || message.Contains("tipo de medios", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return false; }
    }

    private static bool MatchesInvoiceStamp(byte[] bytes, Guid uuid)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxInvoiceXmlBytes
            });
            var document = XDocument.Load(reader);
            var stamps = document.Root?.Element(Cfdi + "Complemento")?.Elements(FiscalStamp + "TimbreFiscalDigital").ToList();
            return document.Root?.Name == Cfdi + "Comprobante" && stamps is { Count: 1 }
                && Guid.TryParseExact(stamps[0].Attribute("UUID")?.Value, "D", out var actual) && actual == uuid;
        }
        catch (XmlException) { return false; }
    }

    private static DateOnly? InvoiceDate(JsonElement row, string name) =>
        DateOnly.TryParseExact(ReadValue(row, name), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static decimal? InvoiceNumber(JsonElement row, string name) =>
        decimal.TryParse(ReadValue(row, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static bool? ReadInvoiceFlag(JsonElement row, string name)
    {
        if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.True) return true;
        if (value.ValueKind == JsonValueKind.False) return false;
        return bool.TryParse(ReadValue(row, name), out var flag) ? flag : null;
    }

    public sealed record InvoiceSummary(string Id, string Number, string Customer, string Status, string Currency,
        DateOnly? Date, DateOnly? DueDate, decimal? Total, decimal? Balance)
    {
        public string CustomerId { get; init; } = "";
    }
    public sealed record InvoicePage(IReadOnlyList<InvoiceSummary> Rows, bool HasMore);
    public sealed record InvoiceLine(string Name, string Description, decimal? Quantity, decimal? Rate, decimal? Total);
    public sealed record InvoiceDetail(InvoiceSummary Invoice, string Reference, decimal? Subtotal, decimal? Tax,
        decimal? Payment, decimal? Credits, DateOnly? LastPayment, Guid? FiscalUuid, IReadOnlyList<InvoiceLine> Lines)
    {
        public string Organization { get; init; } = "";
        public string DataCenter { get; init; } = "";
        public string FiscalStatus { get; init; } = "";
        public bool FiscalUuidPresent { get; init; }
        public bool WasEmailed { get; init; }
        public bool CanBeEmailed { get; init; }
        public string ActionToken { get; init; } = "";
        public string CfdiUse { get; init; } = "";
        public string PaymentForm { get; init; } = "";
    }
    public sealed record InvoiceDownload(byte[] Bytes, string ContentType, string FileName);
}
