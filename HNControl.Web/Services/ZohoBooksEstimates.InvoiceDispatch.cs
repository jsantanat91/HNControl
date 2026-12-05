using System.Security.Cryptography;
using System.Text.Json;

namespace HNControl.Web.Services;

public sealed partial class ZohoBooksEstimates
{
    public sealed record InvoiceEmailPreview(IReadOnlyList<string> To, IReadOnlyList<string> Copies, string Confirmation)
    {
        internal string Subject { get; init; } = "";
        internal string Body { get; init; } = "";
    }

    public async Task<InvoiceEmailPreview> GetInvoiceEmailPreviewAsync(InvoiceDetail invoice, CancellationToken ct)
    {
        if (!ZohoBooksCredentials.IsNumericId(invoice.Invoice.Id) || !ZohoBooksCredentials.IsNumericId(invoice.Invoice.CustomerId))
            throw new InvalidOperationException("La factura o la cuenta de Zoho no es válida.");
        var settings = await RequireConnectionAsync(ct, invoice.Organization, invoice.DataCenter);
        var root = await ReadZohoJsonAsync(settings, $"invoices/{invoice.Invoice.Id}/email", ct);
        if (!root.TryGetProperty("data", out var data) || ReadValue(data, "entity_id") != invoice.Invoice.Id
            || (ReadValue(data, "customer_id") is { Length: > 0 } customerId && customerId != invoice.Invoice.CustomerId))
            throw new InvalidOperationException("Zoho no confirmó los destinatarios de esta factura.");

        var to = InvoiceEmailAddresses(ReadValue(data, "to_mails_str")).ToArray();
        if (to.Length == 0 && data.TryGetProperty("to_contacts", out var contacts) && contacts.ValueKind == JsonValueKind.Array)
            to = contacts.EnumerateArray().Where(x => ReadInvoiceFlag(x, "selected") is true)
                .Select(x => ReadValue(x, "email").Trim()).Where(ClientCommunicationTemplates.IsEmail)
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (to.Length == 0)
            throw new InvalidOperationException("Selecciona un destinatario de facturación en Zoho para este cliente.");

        var cc = InvoiceEmailAddresses(ReadValue(data, "cc_mails_str")).ToArray();
        var subject = ReadValue(data, "subject");
        var body = ReadValue(data, "body");
        var confirmation = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            invoice.ActionToken, to, cc, subject, body
        })));
        return new InvoiceEmailPreview(to, cc, confirmation) { Subject = subject, Body = body };
    }

    internal async Task RequestInvoiceStampAsync(InvoiceDetail invoice, CancellationToken ct)
    {
        var settings = await RequireConnectionAsync(ct, invoice.Organization, invoice.DataCenter);
        await WriteZohoJsonAsync(settings, $"invoices/{invoice.Invoice.Id}/einvoice/push", null, ct, "ZohoBooks.invoices.CREATE");
    }

    internal async Task RequestInvoiceEmailAsync(InvoiceDetail invoice, InvoiceEmailPreview preview, CancellationToken ct)
    {
        var settings = await RequireConnectionAsync(ct, invoice.Organization, invoice.DataCenter);
        await WriteZohoJsonAsync(settings, $"invoices/{invoice.Invoice.Id}/email", new
        {
            to_mail_ids = preview.To,
            cc_mail_ids = preview.Copies,
            subject = OptionalText(preview.Subject),
            body = OptionalText(preview.Body)
        }, ct, "ZohoBooks.invoices.CREATE");
    }

    private static IEnumerable<string> InvoiceEmailAddresses(string value) => value
        .Split([',', ';'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Where(ClientCommunicationTemplates.IsEmail).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
}
