using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace HNControl.Web.Services;

internal sealed record ZohoRecurringSource(ZohoCustomerAccount Account, string Number, string ExistingProfileId,
    string CfdiUse, string Currency, int PaymentTerms, bool? PartialPayments, IReadOnlyList<string> Emails,
    IReadOnlyList<ZohoInvoiceDraftLine> Lines);

public sealed record ZohoRecurringProfile(string Id, string Name, string CustomerId, string CustomerName, string Status,
    DateOnly? Start, DateOnly? End, DateOnly? NextInvoice, DateOnly? LastSent, string BooksUrl);

public sealed partial class ZohoBooksEstimates
{
    internal Task<ZohoBooksCredentials> GetRecurringConnectionAsync(CancellationToken ct) => RequireConnectionAsync(ct);

    internal async Task<ZohoRecurringSource> ReadRecurringSourceAsync(string invoiceId, CancellationToken ct)
    {
        if (!ZohoBooksCredentials.IsNumericId(invoiceId)) throw new ArgumentException("El identificador de factura es inválido.");
        var settings = await RequireConnectionAsync(ct);
        var root = await ReadZohoJsonAsync(settings, $"invoices/{invoiceId}", ct);
        if (!root.TryGetProperty("invoice", out var invoice) || ReadValue(invoice, "invoice_id") != invoiceId)
            throw new InvalidOperationException("Zoho Books no devolvió la factura solicitada.");
        var summary = ReadInvoiceSummary(invoice);
        if (summary.Status is "void" or "cancelled" or "canceled")
            throw new InvalidOperationException("Selecciona una factura vigente como base del perfil recurrente.");

        var account = await ReadCustomerAccountAsync(settings, ReadValue(invoice, "customer_id"), ct);
        var existingProfile = ReadValue(invoice, "recurring_invoice_id");
        if (ZohoBooksCredentials.IsNumericId(existingProfile))
            return new(account, summary.Number, existingProfile, "", summary.Currency, 0, null, [], []);

        if (!string.Equals(account.Customer.CurrencyCode, summary.Currency, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("La moneda de la factura difiere de la ficha de Zoho. Configura el perfil desde Zoho para conservarla.");
        if (!invoice.TryGetProperty("line_items", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Zoho Books no devolvió los conceptos de la factura base.");

        var lines = rows.EnumerateArray().Where(x => ReadValue(x, "line_item_category") is not ("header" or "subtotal")).ToArray();
        if (lines.Length is < 1 or > 25)
            throw new InvalidOperationException("La factura base debe tener entre 1 y 25 conceptos para crear el perfil desde HN Control.");
        if (HasInvoiceAdjustment(invoice) || lines.Any(HasInvoiceAdjustment))
            throw new InvalidOperationException("Esta factura tiene descuentos, cargos, retenciones o precios con impuesto incluido. Configura el perfil desde Zoho para conservar su cálculo.");

        return new(account, summary.Number, "", ReadValue(invoice, "cfdi_usage"), summary.Currency,
            int.TryParse(ReadValue(invoice, "payment_terms"), NumberStyles.None, CultureInfo.InvariantCulture, out var days) ? days : 0,
            ReadInvoiceFlag(invoice, "allow_partial_payments"),
            invoice.TryGetProperty("contact_persons_associated", out var people) && people.ValueKind == JsonValueKind.Array
                ? people.EnumerateArray().Select(x => ReadValue(x, "contact_person_email"))
                    .Where(ClientCommunicationTemplates.IsEmail).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                : [],
            lines.Select(x => new ZohoInvoiceDraftLine
            {
                Name = ReadValue(x, "name"), Description = ReadValue(x, "description"),
                Quantity = InvoiceNumber(x, "quantity") ?? 0, Rate = InvoiceNumber(x, "rate") ?? 0,
                SatProductCode = ReadValue(x, "sat_item_key_code"), SatUnitCode = ReadValue(x, "unitkey_code"),
                TaxId = OptionalId(ReadValue(x, "tax_id")) ?? "none", ItemId = OptionalId(ReadValue(x, "item_id"))
            }).ToList());
    }

    private static bool HasInvoiceAdjustment(JsonElement invoice) =>
        ReadInvoiceFlag(invoice, "is_inclusive_tax") == true
        || OptionalId(ReadValue(invoice, "tds_tax_id")) is not (null or "0")
        || new[] { "shipping_charge", "adjustment", "discount_amount", "discount_total", "tds_amount" }
            .Any(field => (InvoiceNumber(invoice, field) ?? 0) != 0)
        || (decimal.TryParse(ReadValue(invoice, "discount").TrimEnd('%'), NumberStyles.Number,
            CultureInfo.InvariantCulture, out var discount) && discount != 0);

    internal static string RecurrenceKey(ZohoCustomerAccount account, string? invoiceId, string name)
    {
        var document = OptionalId(invoiceId) is { } source ? "invoice:" + source :
            "name:" + account.Customer.Id + ":" + name.Trim().Normalize().ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{account.Connection.DataCenter}|{account.Connection.OrganizationId}|{document}")));
    }

    internal async Task<ZohoRecurringProfile> CreateMonthlyProfileAsync(ZohoCustomerAccount account, string name, string key,
        string cfdiUsage, string taxTreatment, bool partialPayments, string recipientId, DateOnly starts, DateOnly? ends,
        int paymentTerms, IReadOnlyList<ZohoInvoicePayloadLine> preparedLines, CancellationToken ct)
    {
        if (starts <= DateOnly.FromDateTime(AppTime.Today) || ends < starts)
            throw new ZohoMutationException("Elige una fecha de inicio futura y un fin igual o posterior al inicio.", false);
        if (!ZohoBooksCredentials.IsNumericId(recipientId))
            throw new ZohoMutationException("Selecciona un contacto de facturación verificado en Zoho Books.", false);

        var root = await WriteZohoJsonAsync(account.Connection, "recurringinvoices", new
        {
            recurrence_name = name,
            reference_number = "HNC-REC-" + key[..16],
            customer_id = account.Customer.Id,
            currency_id = OptionalId(account.CurrencyId),
            contact_persons_associated = new[]
            {
                new { contact_person_id = recipientId, communication_preference = new { is_email_enabled = true, is_whatsapp_enabled = false } }
            },
            tax_treatment = taxTreatment,
            cfdi_usage = cfdiUsage,
            allow_partial_payments = partialPayments,
            start_date = starts.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            end_date = ends?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            recurrence_frequency = "months",
            repeat_every = 1,
            payment_terms = paymentTerms,
            is_inclusive_tax = false,
            line_items = preparedLines
        }, ct, "ZohoBooks.invoices.CREATE");
        if (!root.TryGetProperty("recurring_invoice", out var value)
            || !TryReadRecurringProfile(account.Connection, value, out var profile)
            || profile.CustomerId != account.Customer.Id || profile.Name != name)
            throw new ZohoMutationException("Zoho Books recibió la solicitud. Consulta el perfil para confirmar el resultado.", true);
        return profile;
    }

    internal async Task<ZohoRecurringProfile?> FindRecurringProfileAsync(string profileName, string customerId,
        string organizationId, string dataCenter, CancellationToken ct)
    {
        var settings = await RequireConnectionAsync(ct, organizationId, dataCenter);
        var result = await ReadZohoJsonAsync(settings,
            $"recurringinvoices?recurrence_name={Uri.EscapeDataString(profileName)}&per_page=30", ct);
        if (!result.TryGetProperty("recurring_invoices", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Zoho Books no devolvió la búsqueda de perfiles recurrentes.");
        var matches = new List<ZohoRecurringProfile>();
        foreach (var row in rows.EnumerateArray())
            if (TryReadRecurringProfile(settings, row, out var profile) && profile.Name == profileName && profile.CustomerId == customerId)
                matches.Add(profile);
        return matches.Count switch
        {
            0 => null,
            1 => matches[0],
            _ => throw new InvalidOperationException("Zoho Books devolvió varios perfiles con la misma referencia. Revisa sus folios en Zoho.")
        };
    }

    internal async Task<ZohoRecurringProfile> GetRecurringProfileAsync(string recurringId, string customerId,
        string organizationId, string dataCenter, CancellationToken ct)
    {
        if (!ZohoBooksCredentials.IsNumericId(recurringId)) throw new ArgumentException("El identificador del perfil es inválido.");
        var settings = await RequireConnectionAsync(ct, organizationId, dataCenter);
        var root = await ReadZohoJsonAsync(settings, $"recurringinvoices/{recurringId}", ct);
        if (!root.TryGetProperty("recurring_invoice", out var row) || !TryReadRecurringProfile(settings, row, out var profile)
            || profile.Id != recurringId || profile.CustomerId != customerId)
            throw new InvalidOperationException("Zoho Books no confirmó el perfil solicitado para este cliente.");
        return profile;
    }

    private static bool TryReadRecurringProfile(ZohoBooksCredentials settings, JsonElement row, out ZohoRecurringProfile profile)
    {
        var id = ReadValue(row, "recurring_invoice_id");
        profile = new(id, ReadValue(row, "recurrence_name"), ReadValue(row, "customer_id"), ReadValue(row, "customer_name"),
            ReadValue(row, "status").ToLowerInvariant(), InvoiceDate(row, "start_date"), InvoiceDate(row, "end_date"),
            InvoiceDate(row, "next_invoice_date"), InvoiceDate(row, "last_sent_date"),
            $"https://books.zoho.{settings.DataCenter}/app/{settings.OrganizationId}#/recurringinvoices/{id}");
        return ZohoBooksCredentials.IsNumericId(id) && ZohoBooksCredentials.IsNumericId(profile.CustomerId) && profile.Name.Length > 0;
    }
}
