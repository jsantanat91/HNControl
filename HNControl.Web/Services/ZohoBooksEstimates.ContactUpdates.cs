using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HNControl.Web.Models;

namespace HNControl.Web.Services;

public sealed partial class ZohoBooksEstimates
{
    private const int ContactPageLimit = 12;
    private const int ContactDetailLimit = 45;
    internal const string ProvisionalContactRfc = "XAXX010101000";
    internal const string ForeignProvisionalContactRfc = "XEXX010101000";
    private static readonly string[] ContactBillingAddressFields =
        ["attention", "address", "street2", "city", "state", "state_code", "country", "fax", "phone"];

    internal sealed record ContactSyncProfile(string Rfc, string LegalName, string PostalCode, string RegimeCode, string RegimeValue);
    internal sealed record ContactSyncTarget(string Id, string DisplayName, string Rfc, string FiscalName, string TaxRegime,
        string TaxTreatment, string PostalCode, string Modified, bool Active, bool Generic, IReadOnlyDictionary<string, string> BillingAddress);
    internal sealed record ContactCatalogResult(string? FiscalId, string? MarkerId, bool Ambiguous);

    internal static ContactSyncProfile ReadContactSyncProfile(Client client)
    {
        var rfc = RequireUniqueRfc(client.Rfc);
        var legal = client.Name.Trim();
        var zip = client.FiscalZipCode?.Trim() ?? "";
        var regime = client.FiscalRegimeCode?.Trim() ?? "";
        if (legal.Length is < 1 or > 200 || legal.Any(char.IsControl) || IsGenericContactName(legal))
            throw new InvalidOperationException("Captura el nombre fiscal individual registrado para este RFC.");
        if (!Regex.IsMatch(zip, @"\A[0-9]{5}\z", RegexOptions.CultureInvariant) || !InvoiceTaxRegimes.TryGetValue(regime, out var taxRegime))
            throw new InvalidOperationException("Completa el código postal fiscal y el régimen SAT en la ficha de HN Control.");
        return new(rfc, legal, zip, regime, taxRegime);
    }

    internal async Task<ContactCatalogResult> InspectContactCatalogAsync(ZohoBooksCredentials settings, ContactSyncProfile? profile,
        string marker, string name, string? email, ContactSyncTarget? current, CancellationToken ct)
    {
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        var markers = new HashSet<string>(StringComparer.Ordinal);
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);
        var unreported = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var normalizedName = CompactContactName(name);
        for (var page = 1; ; page++)
        {
            var endpoint = $"contacts?contact_type=customer&filter_by=Status.All&per_page=200&page={page.ToString(CultureInfo.InvariantCulture)}";
            var response = await ReadZohoJsonAsync(settings, endpoint, ct);
            RequireContactOrganization(response, settings);
            if (!response.TryGetProperty("contacts", out var contacts) || contacts.ValueKind != JsonValueKind.Array ||
                !response.TryGetProperty("page_context", out var pagination) || pagination.ValueKind != JsonValueKind.Object ||
                !pagination.TryGetProperty("has_more_page", out var hasMore) || hasMore.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidOperationException("No se pudo verificar el catálogo de clientes completo de Zoho Books.");
            foreach (var row in contacts.EnumerateArray())
            {
                RequireContactOrganization(row, settings);
                var id = ReadValue(row, "contact_id");
                if (!ZohoBooksCredentials.IsNumericId(id) || !seen.Add(id))
                    throw new InvalidOperationException("El catálogo de Zoho Books cambió durante la consulta. Vuelve a realizar la revisión.");
                var display = ReadValue(row, "contact_name");
                if (HasContactMarker(display, marker)) markers.Add(id);
                else if (normalizedName == CompactContactName(display) || normalizedName == CompactContactName(ReadValue(row, "company_name")) ||
                    (!string.IsNullOrWhiteSpace(email) && string.Equals(email, ReadValue(row, "email").Trim(), StringComparison.OrdinalIgnoreCase)))
                    ambiguous.Add(id);

                if (profile == null) continue;
                if (id == current?.Id)
                {
                    if (current.Rfc == profile.Rfc) candidates.Add(id);
                    continue;
                }
                var rawRfc = ReadValue(row, "tax_reg_no");
                var validRfc = ValidOwnRfc(rawRfc);
                if (validRfc == profile.Rfc)
                    candidates.Add(id);
                else if (LevantamientoSurveyService.NormalizeId(rawRfc) is not (ProvisionalContactRfc or ForeignProvisionalContactRfc) &&
                    validRfc.Length == 0)
                    unreported.Add(id);
                if (candidates.Count > 1) throw ContactCollision();
            }
            if (hasMore.ValueKind == JsonValueKind.False) break;
            if (page == ContactPageLimit)
                throw new InvalidOperationException("El catálogo de Zoho es demasiado amplio para comprobar si hay RFC duplicados. Revisa la cuenta en Zoho Books.");
        }
        if (current != null && !seen.Contains(current.Id))
            throw new InvalidOperationException("Zoho Books no incluyó el contacto vinculado en su catálogo.");
        if (markers.Count > 1) throw new InvalidOperationException("Hay varios contactos con la referencia de este cliente en Zoho Books.");
        if (unreported.Count > ContactDetailLimit)
            throw new InvalidOperationException("Zoho Books no informó todos los RFC en el catálogo. Revisa la ficha y los duplicados directamente en Zoho.");
        foreach (var batch in unreported.Chunk(4))
        {
            var details = await Task.WhenAll(batch.Select(id => ReadContactForSyncAsync(settings, id, ct)));
            foreach (var detailsRow in details)
                if (ValidOwnRfc(detailsRow.Rfc) == profile!.Rfc) candidates.Add(detailsRow.Id);
            if (candidates.Count > 1) throw ContactCollision();
        }
        var match = candidates.SingleOrDefault();
        var marked = markers.SingleOrDefault();
        if (current != null && (match != null && match != current.Id || marked != null && marked != current.Id) ||
            match != null && marked != null && match != marked)
            throw ContactCollision();
        return new(match, marked, ambiguous.Any(id => id != match && id != marked && id != current?.Id));
    }

    internal async Task<ContactSyncTarget> ReadContactForSyncAsync(ZohoBooksCredentials settings, string id, CancellationToken ct)
    {
        if (!ZohoBooksCredentials.IsNumericId(id)) throw new InvalidOperationException("El identificador de contacto de Zoho no es válido.");
        var root = await ReadZohoJsonAsync(settings, $"contacts/{id}", ct);
        RequireContactOrganization(root, settings);
        if (!root.TryGetProperty("contact", out var raw) || ReadValue(raw, "contact_id") != id ||
            !ReadValue(raw, "contact_type").Equals("customer", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Zoho Books no devolvió el contacto solicitado.");
        RequireContactOrganization(raw, settings);
        var fiscal = ReadInvoiceFiscalProfile(raw);
        var name = ReadValue(raw, "contact_name");
        var company = ReadValue(raw, "company_name");
        var address = new Dictionary<string, string>(StringComparer.Ordinal);
        if (raw.TryGetProperty("billing_address", out var billing) && billing.ValueKind == JsonValueKind.Object)
            foreach (var field in ContactBillingAddressFields)
                if (billing.TryGetProperty(field, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                    address[field] = ReadValue(billing, field);
        return new(id, name, LevantamientoSurveyService.NormalizeId(ReadValue(raw, "tax_reg_no")), fiscal.LegalName,
            fiscal.TaxRegime, fiscal.TaxTreatment, fiscal.PostalCode, ReadValue(raw, "last_modified_time"),
            ReadValue(raw, "status").Equals("active", StringComparison.OrdinalIgnoreCase),
            IsGenericContactName(name) || IsGenericContactName(company) || IsGenericContactName(fiscal.LegalName), address);
    }

    internal static void RequireContactForSync(ContactSyncTarget contact, ContactSyncProfile profile)
    {
        if (contact.Generic || contact.Rfc is ProvisionalContactRfc or ForeignProvisionalContactRfc)
            throw new InvalidOperationException("La cuenta compartida Público en general se conserva. Selecciona o registra un contacto propio en Zoho Books.");
        if (!contact.Active || contact.DisplayName.Length == 0)
            throw new InvalidOperationException("El contacto individual debe estar activo en Zoho Books.");
        if (contact.Rfc != profile.Rfc)
            throw new InvalidOperationException("El RFC de Zoho Books debe coincidir exactamente con el RFC propio de HN Control.");
        if (contact.TaxTreatment is not ("home_country_mexico" or "border_region_mexico"))
            throw new InvalidOperationException("Confirma el tratamiento fiscal mexicano del contacto en Zoho Books antes de sincronizar.");
    }

    internal static bool SameContactRegime(ContactSyncTarget contact, ContactSyncProfile profile) =>
        contact.TaxRegime == profile.RegimeCode || contact.TaxRegime == profile.RegimeValue;

    internal async Task WriteContactFiscalProfileAsync(ZohoBooksCredentials settings, ContactSyncTarget target,
        ContactSyncProfile profile, bool upgrade, string marker, CancellationToken ct)
    {
        if (upgrade) RequireProvisionalContact(target, marker);
        else RequireContactForSync(target, profile);
        var payload = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["contact_name"] = target.DisplayName, ["contact_type"] = "customer", ["tax_reg_no"] = profile.Rfc,
            ["tax_treatment"] = upgrade && target.TaxTreatment == "non_mexico" ? "home_country_mexico" : target.TaxTreatment
        };
        if (target.FiscalName != profile.LegalName) payload["legal_name"] = profile.LegalName;
        if (!SameContactRegime(target, profile)) payload["tax_regime"] = profile.RegimeValue;
        if (target.PostalCode != profile.PostalCode)
        {
            var address = new Dictionary<string, string>(target.BillingAddress, StringComparer.Ordinal) { ["zip"] = profile.PostalCode };
            payload["billing_address"] = address;
        }
        if (!upgrade && payload.Count == 4) return;
        await WriteZohoJsonAsync(settings, $"contacts/{target.Id}", payload, ct, "ZohoBooks.contacts.UPDATE", HttpMethod.Put);
    }

    internal static bool HasContactMarker(string value, string marker) => value.EndsWith($" [{marker}]", StringComparison.Ordinal);
    internal static bool CanUseContactPreliminaryRfc(string? rfc) => string.IsNullOrWhiteSpace(rfc) ||
        LevantamientoSurveyService.NormalizeId(rfc) is ProvisionalContactRfc or ForeignProvisionalContactRfc;

    private static bool IsProvisionalContactTax(string rfc, string treatment) => (rfc, treatment) is
        ("" or ProvisionalContactRfc, "home_country_mexico") or (ForeignProvisionalContactRfc, "non_mexico");

    internal static void RequireProvisionalContact(ContactSyncTarget target, string marker)
    {
        if (!target.Active || target.Generic || !HasContactMarker(target.DisplayName, marker) || !IsProvisionalContactTax(target.Rfc, target.TaxTreatment))
            throw new InvalidOperationException("Zoho Books no confirma la identidad del contacto provisional individual.");
    }

    internal async Task<ZohoCustomerAccount> ReadBoundCustomerAsync(ZohoBooksCredentials settings, string id, string? fiscalRfc,
        string? marker, CancellationToken ct)
    {
        var account = await ReadCustomerAccountAsync(settings, id, ct);
        if (IsGenericContactName(account.Customer.Name) || IsGenericContactName(account.CompanyName) ||
            IsGenericContactName(account.FiscalProfile.LegalName))
            throw new InvalidOperationException("Selecciona un contacto individual de Zoho Books.");
        if (fiscalRfc != null) EnsureMatchingRfc(account, fiscalRfc);
        else if (!account.IsActive || marker == null || !HasContactMarker(account.Customer.Name, marker) ||
            !IsProvisionalContactTax(account.Rfc, account.FiscalProfile.TaxTreatment))
            throw new InvalidOperationException("Sincroniza el contacto provisional individual para continuar.");
        return account;
    }

    internal async Task<string> CreateContactForSyncAsync(ZohoBooksCredentials settings, Client client, ContactSyncProfile? profile,
        string marker, string? email, CancellationToken ct)
    {
        var displayName = LevantamientoSurveyService.Clip(client.Name.Trim(), 62) + $" [{marker}]";
        var foreign = profile == null && LevantamientoSurveyService.NormalizeId(client.Rfc) == ForeignProvisionalContactRfc;
        var payload = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["contact_name"] = displayName,
            ["contact_type"] = "customer",
            ["customer_sub_type"] = client.Type == ClientType.Fisica ? "individual" : "business",
            ["tax_treatment"] = foreign ? "non_mexico" : "home_country_mexico",
            ["tax_reg_no"] = profile?.Rfc ?? (foreign ? ForeignProvisionalContactRfc : ProvisionalContactRfc)
        };
        if (client.Type == ClientType.Moral) payload["company_name"] = LevantamientoSurveyService.Clip(client.Name, 100);
        if (profile != null)
        {
            payload["legal_name"] = profile.LegalName;
            payload["tax_regime"] = profile.RegimeValue;
            payload["billing_address"] = new { zip = profile.PostalCode };
        }
        if (email != null)
        {
            var primary = string.IsNullOrWhiteSpace(client.ContactName) ? client.Name : client.ContactName;
            payload["contact_persons"] = new[]
            {
                new { first_name = LevantamientoSurveyService.Clip(primary, 100), email, is_primary_contact = true, enable_portal = false }
            };
        }
        var response = await WriteZohoJsonAsync(settings, "contacts", payload, ct, "ZohoBooks.contacts.CREATE");
        if (!response.TryGetProperty("contact", out var raw) || !ZohoBooksCredentials.IsNumericId(ReadValue(raw, "contact_id")) ||
            !HasContactMarker(ReadValue(raw, "contact_name"), marker))
            throw new ZohoMutationException("Zoho recibió la creación. Vuelve a consultar el cliente para recuperar el contacto.", true);
        return ReadValue(raw, "contact_id");
    }

    internal static bool IsGenericContactName(string? value)
    {
        var words = CompactContactName(value);
        return words.Contains("PUBLICO EN GENERAL", StringComparison.Ordinal) || words.Contains("PUBLICO GENERAL", StringComparison.Ordinal)
            || words is "CLIENTE GENERICO" or "CLIENTE GENERICO NACIONAL" or "CONSUMIDOR FINAL" or "GENERAL PUBLIC";
    }

    private static string CompactContactName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var characters = value.Normalize(NormalizationForm.FormD).Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            .Select(c => char.IsLetterOrDigit(c) ? char.ToUpperInvariant(c) : ' ').ToArray();
        return string.Join(" ", new string(characters).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static void RequireContactOrganization(JsonElement json, ZohoBooksCredentials settings)
    {
        var returned = ReadValue(json, "organization_id");
        if (returned.Length > 0 && returned != settings.OrganizationId)
            throw new InvalidOperationException("Zoho Books respondió con una organización distinta de la conexión configurada.");
    }

    private static InvalidOperationException ContactCollision() =>
        new("Hay más de un contacto activo de Zoho Books con ese RFC. Resuelve el duplicado antes de sincronizar.");
}
