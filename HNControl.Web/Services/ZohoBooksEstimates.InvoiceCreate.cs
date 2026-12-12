using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using HNControl.Web.Models;
using Microsoft.AspNetCore.Http;

namespace HNControl.Web.Services;

public sealed class InvoiceCreationRequest
{
    [Required] public string CustomerId { get; set; } = "";
    public DateOnly IssueDate { get; set; }
    public DateOnly? DueDate { get; set; }
    [Required] public string CfdiUseCode { get; set; } = "";
    [MaxLength(2000)] public string? Notes { get; set; }
    public bool IncludesTax { get; set; }
    public List<ZohoInvoiceDraftLine> Lines { get; set; } = [];
}

public sealed class ZohoInvoiceDraftLine
{
    [Required, MaxLength(160)] public string Name { get; set; } = "";
    [MaxLength(500)] public string? Description { get; set; }
    public decimal Quantity { get; set; } = 1;
    public decimal Rate { get; set; }
    [Required, MaxLength(8)] public string SatProductCode { get; set; } = "";
    [Required, MaxLength(3)] public string SatUnitCode { get; set; } = "";
    [Required] public string? TaxId { get; set; }
    public string? ItemId { get; set; }
    internal decimal? SourceDiscountAmount { get; set; }
}

internal sealed record ZohoInvoiceFiscalProfile(string LegalName, string TaxRegime, string PostalCode, string TaxTreatment,
    IReadOnlyDictionary<string, IReadOnlyList<string>> ContactPeople)
{
    public string Country { get; init; } = "";
}

public sealed record ZohoInvoiceTax(string Id, string Name, decimal Rate);
public sealed record ZohoInvoiceCatalogItem(string Id, string Name, decimal? Rate, string ProductCode, string UnitCode, string TaxId);

internal sealed record ZohoInvoiceEstimateSource(ZohoCustomerAccount Account, string Id, string Number, bool IncludesTax,
    decimal Total, string Currency, ZohoInvoiceEstimateCharges Charges, List<ZohoInvoiceDraftLine> Lines)
{
    public string Reference { get; init; } = "";
}

internal sealed record ZohoInvoiceEstimateCharges(decimal? Discount, string? DiscountType, bool? DiscountBeforeTax,
    decimal? ShippingCharge, decimal? Adjustment, string? AdjustmentDescription, decimal? ExchangeRate);

internal sealed record ZohoInvoicePayloadLine(string name, string? description, decimal quantity, decimal rate,
    string sat_item_key_code, string unitkey_code, string? tax_id, string? item_id, decimal? discount_amount);

public sealed partial class ZohoBooksEstimates
{
    private static readonly Dictionary<string, string> InvoiceTaxRegimes = new(StringComparer.Ordinal)
    {
        ["601"] = "general_legal_person", ["603"] = "legal_entities_non_profit", ["605"] = "wages_salaries_income",
        ["606"] = "lease", ["607"] = "property_disposal_acquisition", ["608"] = "other_income",
        ["610"] = "resident_abroad", ["611"] = "divident_income", ["612"] = "individual_business_professional",
        ["614"] = "interest_income", ["615"] = "income_obtaining_price", ["616"] = "no_tax_obligation",
        ["620"] = "production_cooperative_societies", ["621"] = "tax_incorporation", ["622"] = "agricultural_livestock",
        ["623"] = "optional_group_of_companies", ["624"] = "coordinated", ["625"] = "income_through_technology_platform",
        ["626"] = "simplified_trust"
    };

    internal static readonly IReadOnlyDictionary<string, (string ZohoKey, string Label)> InvoiceCfdiUses =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["G01"] = ("acquisition_of_merchandise", "Adquisición de mercancías"),
            ["G02"] = ("return_discount_bonus", "Devoluciones, descuentos o bonificaciones"),
            ["G03"] = ("general_expense", "Gastos en general"),
            ["I01"] = ("buildings", "Construcciones"),
            ["I02"] = ("furniture_office_equipment", "Mobiliario y equipo de oficina"),
            ["I03"] = ("transport_equipment", "Equipo de transporte"),
            ["I04"] = ("computer_equipment", "Equipo de cómputo y accesorios"),
            ["I05"] = ("dye_molds_tools", "Dados, troqueles, moldes, matrices y herramental"),
            ["I06"] = ("telephone_communication", "Comunicaciones telefónicas"),
            ["I07"] = ("satellite_communication", "Comunicaciones satelitales"),
            ["I08"] = ("other_machinery_equipment", "Otra maquinaria y equipo"),
            ["D01"] = ("hospital_expense", "Honorarios médicos, dentales y gastos hospitalarios"),
            ["D02"] = ("medical_expense_disability", "Gastos médicos por incapacidad o discapacidad"),
            ["D03"] = ("funeral_expense", "Gastos funerales"),
            ["D04"] = ("donation", "Donativos"),
            ["D05"] = ("interest_mortage_loans", "Intereses reales por créditos hipotecarios"),
            ["D06"] = ("contribution_sar", "Aportaciones voluntarias al SAR"),
            ["D07"] = ("medical_expense_insurance_pormium", "Primas por seguros de gastos médicos"),
            ["D08"] = ("school_transportation_expense", "Gastos de transportación escolar obligatoria"),
            ["D09"] = ("deposit_saving_account", "Depósitos en cuentas para el ahorro"),
            ["D10"] = ("payment_educational_service", "Pagos por servicios educativos"),
            ["S01"] = ("no_tax_effect", "Sin efectos fiscales")
        };

    internal static string ResolveInvoiceCfdiUse(Client client, string? cfdiUseCode)
    {
        var code = (cfdiUseCode ?? client.CfdiUseCodeDefault)?.Trim().ToUpperInvariant() ?? "";
        if (!InvoiceCfdiUses.TryGetValue(code, out var usage))
            throw new InvalidOperationException("Selecciona el uso de CFDI indicado por el cliente.");
        return usage.ZohoKey;
    }

    private static ZohoInvoiceFiscalProfile ReadInvoiceFiscalProfile(JsonElement contact)
    {
        var postalCode = contact.TryGetProperty("billing_address", out var address) ? ReadValue(address, "zip").Trim() : "";
        var people = new List<(string Id, string Email)>();
        if (contact.TryGetProperty("contact_persons", out var contacts) && contacts.ValueKind == JsonValueKind.Array)
        {
            foreach (var person in contacts.EnumerateArray())
            {
                var id = ReadValue(person, "contact_person_id");
                var email = ReadValue(person, "email").Trim();
                if (ZohoBooksCredentials.IsNumericId(id) && ClientCommunicationTemplates.IsEmail(email)) people.Add((id, email));
            }
        }
        return new(ReadValue(contact, "legal_name").Trim(), ReadValue(contact, "tax_regime"), postalCode,
            ReadValue(contact, "tax_treatment"), people.GroupBy(p => p.Email, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(p => p.Id).Distinct().ToList(), StringComparer.OrdinalIgnoreCase))
        {
            Country = address.ValueKind == JsonValueKind.Object ? ReadValue(address, "country").Trim() : ""
        };
    }

    internal static ZohoInvoiceFiscalProfile RequireInvoiceFiscalProfile(ZohoCustomerAccount customer, Client client)
    {
        var p = customer.FiscalProfile;
        var profile = ReadContactSyncProfile(client);
        if (!string.Equals(p.LegalName, profile.LegalName, StringComparison.OrdinalIgnoreCase)
            || p.PostalCode != profile.PostalCode || (p.TaxRegime != profile.RegimeCode && p.TaxRegime != profile.RegimeValue)
            || (p.Country.Length > 0 || client.ZohoBillingProfileJson != null) && !IsMexico(p.Country)
            || p.TaxTreatment is not ("home_country_mexico" or "border_region_mexico")
            || profile.TaxTreatment != null && p.TaxTreatment != profile.TaxTreatment)
            throw new InvalidOperationException("El nombre fiscal, código postal, país, régimen y tratamiento de IVA deben coincidir. Revisa la ficha y usa Sincronizar con Zoho.");
        return p;
    }

    internal static string? InvoiceRecipientId(ZohoCustomerAccount account, Client client)
    {
        var billingEmail = ClientBillingProfile.Value(client.BillingEmail);
        if (billingEmail == null) return null;
        if (account.FiscalProfile.ContactPeople.TryGetValue(billingEmail, out var ids) && ids.Count == 1)
            return ids[0];
        if (client.ZohoBillingProfileJson == null || string.Equals(account.Customer.Email, billingEmail, StringComparison.OrdinalIgnoreCase))
            return null;
        throw new InvalidOperationException("Sincroniza el correo de facturación desde la ficha del cliente. Zoho debe identificar un único contacto para ese correo.");
    }

    internal async Task<IReadOnlyList<ZohoInvoiceTax>> GetInvoiceTaxesAsync(ZohoBooksCredentials account, CancellationToken ct)
    {
        var taxes = new List<ZohoInvoiceTax>();
        for (var page = 1; page <= 10; page++)
        {
            var root = await ReadZohoJsonAsync(account, $"settings/taxes?page={page}&per_page=200", ct);
            if (!root.TryGetProperty("taxes", out var rows) || rows.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("Zoho Books no devolvió el catálogo de impuestos. Verifica el permiso ZohoBooks.settings.READ.");
            foreach (var row in rows.EnumerateArray())
            {
                var id = ReadValue(row, "tax_id");
                var name = ReadValue(row, "tax_name");
                var rate = InvoiceNumber(row, "tax_percentage");
                if (ZohoBooksCredentials.IsNumericId(id) && name.Length > 0 && rate.HasValue
                    && ReadValue(row, "status") is not "inactive" && InvoiceFlag(row, "is_active") is not false)
                    taxes.Add(new(id, name, rate.Value));
            }
            if (!InvoiceHasMorePages(root)) return taxes.DistinctBy(x => x.Id).OrderBy(x => x.Name).ToArray();
        }
        throw new InvalidOperationException("El catálogo de impuestos de Zoho Books excede el límite de consulta.");
    }

    internal Task<ZohoBooksCredentials> GetInvoiceConnectionAsync(CancellationToken ct) => RequireConnectionAsync(ct);

    internal async Task<IReadOnlyList<ZohoInvoiceCatalogItem>> GetInvoiceCatalogAsync(ZohoBooksCredentials account, CancellationToken ct)
    {
        var result = await ReadZohoJsonAsync(account, "items?filter_by=Status.Active&sort_column=name&per_page=200", ct);
        if (!result.TryGetProperty("items", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Zoho Books no devolvió el catálogo de productos y servicios.");
        return rows.EnumerateArray().Select(ReadInvoiceCatalogItem).Where(item => ZohoBooksCredentials.IsNumericId(item.Id))
            .DistinctBy(item => item.Id).ToArray();
    }

    internal async Task<ZohoInvoiceCatalogItem> GetInvoiceCatalogItemAsync(ZohoBooksCredentials account, string itemId, CancellationToken ct)
    {
        if (!ZohoBooksCredentials.IsNumericId(itemId)) throw new InvalidOperationException("Selecciona un concepto válido del catálogo de Zoho Books.");
        var result = await ReadZohoJsonAsync(account, $"items/{itemId}", ct);
        if (!result.TryGetProperty("item", out var item) || ReadValue(item, "item_id") != itemId || ReadValue(item, "status") != "active")
            throw new InvalidOperationException("El concepto del catálogo debe estar activo en Zoho Books.");
        return ReadInvoiceCatalogItem(item);
    }

    private static ZohoInvoiceCatalogItem ReadInvoiceCatalogItem(JsonElement item) => new(ReadValue(item, "item_id"), ReadValue(item, "name"),
        InvoiceNumber(item, "rate"), ReadValue(item, "sat_item_key_code"), ReadValue(item, "unitkey_code"), ReadValue(item, "tax_id"));

    internal static IReadOnlyList<ZohoInvoicePayloadLine> PrepareInvoiceLines(IReadOnlyList<ZohoInvoiceDraftLine> lines,
        IReadOnlyList<ZohoInvoiceTax> taxes)
    {
        if (lines.Count is < 1 or > 25) throw new InvalidOperationException("Captura entre 1 y 25 conceptos.");
        var prepared = new List<ZohoInvoicePayloadLine>(lines.Count);
        foreach (var line in lines)
        {
            var name = line.Name?.Trim() ?? "";
            var desc = OptionalText(line.Description);
            var product = line.SatProductCode?.Trim() ?? "";
            var unit = line.SatUnitCode?.Trim().ToUpperInvariant() ?? "";
            if (name.Length is < 1 or > 160 || desc is { Length: > 500 })
                throw new InvalidOperationException("Revisa el nombre y la descripción de cada concepto.");
            if (line.Quantity is <= 0 or > 1000000 || line.Rate is < 0 or > 100000000
                || decimal.Round(line.Quantity, 6) != line.Quantity || decimal.Round(line.Rate, 6) != line.Rate)
                throw new InvalidOperationException("Revisa las cantidades y precios. Usa un máximo de seis decimales.");
            if (!Regex.IsMatch(product, @"\A[0-9]{8}\z", RegexOptions.CultureInvariant)
                || !Regex.IsMatch(unit, @"\A[A-Z0-9]{2,3}\z", RegexOptions.CultureInvariant))
                throw new InvalidOperationException("Captura la clave de producto de ocho dígitos y la clave de unidad SAT de cada concepto.");
            if (line.TaxId != "none" && !taxes.Any(tax => tax.Id == line.TaxId))
                throw new InvalidOperationException("Selecciona un impuesto del catálogo de Zoho Books para cada concepto o marca el concepto sin impuesto.");
            prepared.Add(new(name, desc, line.Quantity, line.Rate, product, unit,
                OptionalId(line.TaxId), line.TaxId == "none" ? null : OptionalId(line.ItemId), line.SourceDiscountAmount));
        }
        return prepared;
    }

    internal async Task<InvoiceSummary> CreateInvoiceDraftAsync(ZohoCustomerAccount account, ZohoInvoiceFiscalProfile fiscal,
        InvoiceCreationRequest draft, IReadOnlyList<ZohoInvoicePayloadLine> lines, string cfdiUsage,
        ZohoInvoiceDraftOperation operation, ZohoInvoiceEstimateCharges? charges, string? recipientId, int? paymentDays,
        CancellationToken ct)
    {
        var endpoint = lines.Any(x => x.item_id == null) ? "invoices?send=false&is_quick_create=true" : "invoices?send=false";
        var result = await WriteZohoJsonAsync(account.Connection, endpoint, new
        {
            customer_id = account.Customer.Id,
            contact_persons = recipientId == null ? null : new[] { recipientId },
            currency_id = OptionalId(account.CurrencyId),
            date = draft.IssueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            due_date = draft.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            payment_terms = paymentDays,
            reference_number = operation.Reference,
            invoiced_estimate_id = operation.EstimateId,
            tax_treatment = fiscal.TaxTreatment,
            cfdi_usage = cfdiUsage,
            notes = OptionalText(draft.Notes),
            is_inclusive_tax = draft.IncludesTax,
            discount_type = charges?.DiscountType,
            is_discount_before_tax = charges?.DiscountBeforeTax,
            discount = charges?.Discount,
            shipping_charge = charges?.ShippingCharge,
            adjustment = charges?.Adjustment,
            adjustment_description = charges?.AdjustmentDescription,
            exchange_rate = charges?.ExchangeRate,
            send = false,
            line_items = lines
        }, ct, "ZohoBooks.invoices.CREATE");
        if (!result.TryGetProperty("invoice", out var invoice) || !MatchesInvoiceReference(invoice, account.Customer.Id, operation.Reference)
            || ReadValue(invoice, "status") != "draft")
            throw new ZohoMutationException("Zoho Books recibió la solicitud. Consulta la referencia antes de volver a crear la factura.", true);
        return ReadInvoiceSummary(invoice);
    }

    internal async Task<InvoiceSummary?> ReconcileInvoiceDraftAsync(ZohoInvoiceDraftOperation operation, CancellationToken ct)
    {
        var settings = await RequireConnectionAsync(ct, operation.OrganizationId, operation.DataCenter);
        InvoiceSummary? match = null;
        // Confirm the full reference and recipient before adopting a result.
        for (var page = 1; page <= 10; page++)
        {
            var query = QueryString.Create(new Dictionary<string, string?>
            {
                ["customer_id"] = operation.CustomerId, ["reference_number"] = operation.Reference,
                ["page"] = page.ToString(CultureInfo.InvariantCulture), ["per_page"] = "100"
            });
            var result = await ReadZohoJsonAsync(settings, "invoices" + query, ct);
            if (!result.TryGetProperty("invoices", out var rows) || rows.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("Zoho Books no devolvió el resultado de la búsqueda por referencia.");
            foreach (var invoice in rows.EnumerateArray())
            {
                if (!MatchesInvoiceReference(invoice, operation.CustomerId, operation.Reference)) continue;
                if (match != null) throw new InvalidOperationException("Zoho Books tiene varias facturas con esta referencia. Revisa la cuenta en Zoho Books.");
                match = ReadInvoiceSummary(invoice);
            }
            if (!InvoiceHasMorePages(result)) return match;
        }
        throw new InvalidOperationException("Zoho Books no pudo acotar la búsqueda de la factura. Busca la referencia directamente en Zoho Books.");
    }

    internal async Task<ZohoInvoiceEstimateSource> ReadAcceptedEstimateForInvoiceAsync(string estimateId, Client client,
        string? organizationId, string? dataCenter, CancellationToken ct)
    {
        if (!ZohoBooksCredentials.IsNumericId(estimateId)) throw new InvalidOperationException("Falta vincular la estimación en Zoho Books.");
        var settings = await RequireConnectionAsync(ct, organizationId, dataCenter);
        var result = await ReadZohoJsonAsync(settings, $"estimates/{estimateId}", ct);
        if (!result.TryGetProperty("estimate", out var estimate) || ReadValue(estimate, "estimate_id") != estimateId
            || ReadValue(estimate, "status") != "accepted" || InvoiceFlag(estimate, "is_invoiced") is true
            || ZohoBooksCredentials.IsNumericId(ReadValue(estimate, "invoice_id"))
            || (estimate.TryGetProperty("invoices", out var invoices) && invoices.ValueKind == JsonValueKind.Array && invoices.GetArrayLength() > 0))
            throw new InvalidOperationException("Sólo se pueden precargar estimaciones aceptadas del cliente seleccionado.");
        var account = await GetVerifiedCustomerAsync(ReadValue(estimate, "customer_id"), client.Rfc, settings.OrganizationId, settings.DataCenter, ct);
        var currency = ReadValue(estimate, "currency_code");
        if (currency.Length is < 3 or > 10 || !string.Equals(currency, account.Customer.CurrencyCode, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("La moneda de la estimación es distinta de la cuenta del cliente. Convierte la estimación en Zoho Books para conservar la moneda original.");
        var total = InvoiceNumber(estimate, "total");
        if (!total.HasValue) throw new InvalidOperationException("Zoho Books no devolvió el total de la estimación.");
        if (!estimate.TryGetProperty("line_items", out var rows) || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() is < 1 or > 25)
            throw new InvalidOperationException("La estimación debe tener entre 1 y 25 conceptos precargables.");
        var charges = ReadEstimateCharges(estimate, rows);
        var items = new List<ZohoInvoiceDraftLine>();
        foreach (var row in rows.EnumerateArray())
        {
            var quantity = InvoiceNumber(row, "quantity");
            var rate = InvoiceNumber(row, "rate");
            if (quantity is null or <= 0 || rate is null or < 0)
                throw new InvalidOperationException("Zoho Books no devolvió las cantidades y precios válidos de la estimación.");
            items.Add(new()
            {
                Name = ReadValue(row, "name"), Description = OptionalText(ReadValue(row, "description")),
                Quantity = quantity.Value, Rate = rate.Value, SatProductCode = ReadValue(row, "sat_item_key_code"),
                SatUnitCode = ReadValue(row, "unitkey_code"), TaxId = OptionalId(ReadValue(row, "tax_id")),
                ItemId = OptionalId(ReadValue(row, "item_id")),
                SourceDiscountAmount = charges.DiscountType == "item_level" ? NonZeroNumber(row, "discount_amount") : null
            });
        }
        var number = ReadValue(estimate, "estimate_number");
        return new(account, estimateId, number, InvoiceFlag(estimate, "is_inclusive_tax") is true, total.Value, currency, charges, items)
        {
            Reference = ReadValue(estimate, "reference_number")
        };
    }

    private static ZohoInvoiceEstimateCharges ReadEstimateCharges(JsonElement estimate, JsonElement rows)
    {
        const string unsupported = "La estimación contiene un ajuste o una retención que este formulario no puede reproducir. Conviértela desde Zoho Books.";
        if (NonZeroNumber(estimate, "tds_amount") != null || NonZeroNumber(estimate, "shipping_charge_tax_amount") != null
            || rows.EnumerateArray().Any(row => OptionalId(ReadValue(row, "tds_tax_id")) is not (null or "0")))
            throw new InvalidOperationException(unsupported);

        var type = ReadValue(estimate, "discount_type");
        var lineDiscounts = rows.EnumerateArray().Select(row => NonZeroNumber(row, "discount_amount") ?? 0m).Sum();
        var invoiceDiscount = NonZeroNumber(estimate, "discount_amount");
        var beforeTax = InvoiceFlag(estimate, "is_discount_before_tax");
        if ((invoiceDiscount.HasValue || lineDiscounts != 0) && (type is not ("item_level" or "entity_level") || beforeTax is null)
            || (type == "item_level" && invoiceDiscount.HasValue && invoiceDiscount.Value != lineDiscounts)
            || (type == "entity_level" && lineDiscounts != 0)
            || rows.EnumerateArray().Any(row => HasUnmappedDiscount(row, NonZeroNumber(row, "discount_amount"))))
            throw new InvalidOperationException(unsupported);
        if (invoiceDiscount is null && lineDiscounts == 0)
        {
            if (HasUnmappedDiscount(estimate, invoiceDiscount)) throw new InvalidOperationException(unsupported);
            type = "";
            beforeTax = null;
        }
        var adjustment = NonZeroNumber(estimate, "adjustment");
        return new(type == "entity_level" ? invoiceDiscount : null, OptionalText(type), beforeTax,
            NonZeroNumber(estimate, "shipping_charge"), adjustment,
            adjustment.HasValue ? OptionalText(ReadValue(estimate, "adjustment_description")) : null,
            InvoiceNumber(estimate, "exchange_rate") is > 0 and var exchangeRate ? exchangeRate : null);
    }

    private static bool HasUnmappedDiscount(JsonElement row, decimal? amount)
    {
        var raw = ReadValue(row, "discount").Trim().TrimEnd('%');
        return amount == null && raw.Length > 0
            && (!decimal.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var discount) || discount != 0);
    }

    private static decimal? NonZeroNumber(JsonElement row, string property)
    {
        var raw = ReadValue(row, property);
        if (raw.Length == 0) return null;
        var amount = InvoiceNumber(row, property);
        if (amount.HasValue) return amount == 0 ? null : amount;
        throw new InvalidOperationException("Zoho Books devolvió un ajuste que no se puede convertir. Revisa la estimación en Zoho Books.");
    }

    private static bool MatchesInvoiceReference(JsonElement invoice, string customerId, string reference) =>
        ZohoBooksCredentials.IsNumericId(ReadValue(invoice, "invoice_id")) && ReadValue(invoice, "invoice_number").Length is > 0 and <= 100
        && ReadValue(invoice, "customer_id") == customerId && ReadValue(invoice, "reference_number") == reference;

    private static bool InvoiceHasMorePages(JsonElement root) => root.TryGetProperty("page_context", out var context)
        && context.ValueKind == JsonValueKind.Object && context.TryGetProperty("has_more_page", out var flag) && flag.ValueKind == JsonValueKind.True;

    private static bool? InvoiceFlag(JsonElement row, string name) => row.TryGetProperty(name, out var flag)
        && bool.TryParse(flag.ToString(), out var value) ? value : null;
}
