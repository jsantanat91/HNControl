using System.Globalization;
using System.Text.Json;
using HNControl.Web.Models;
using static HNControl.Web.Services.ZohoClientContactSync;

namespace HNControl.Web.Services;

public sealed partial class ZohoBooksEstimates
{
    internal sealed record SyncPerson(string Id, string FirstName, string LastName, string Email, string Phone, string Mobile,
        bool Primary);
    internal sealed record PersonWrite(SyncPerson? Existing, Dictionary<string, object> Fields, bool MakePrimary);
    internal sealed record ContactWrite(Dictionary<string, object> Fields, List<Change> Changes, List<PersonWrite> People);

    internal static bool IsFiscalZip(string value) => value.Length == 5 && value != "00000" && value.All(char.IsAsciiDigit);

    internal static bool IsMexico(string country) => CompactContactName(country) is "MEXICO" or "MX";

    private static IReadOnlyList<SyncPerson> ReadSyncPeople(JsonElement contact)
    {
        if (!contact.TryGetProperty("contact_persons", out var people) || people.ValueKind != JsonValueKind.Array) return [];
        var primary = ReadValue(contact, "primary_contact_id");
        return people.EnumerateArray().Select(person =>
        {
            var id = ReadValue(person, "contact_person_id");
            return new SyncPerson(id, ReadValue(person, "first_name").Trim(), ReadValue(person, "last_name").Trim(),
                ReadValue(person, "email").Trim(), ReadValue(person, "phone").Trim(), ReadValue(person, "mobile").Trim(),
                InvoiceFlag(person, "is_primary_contact") == true || id.Length > 0 && id == primary);
        }).ToArray();
    }

    internal static ContactWrite BuildContactWrite(Client client, ContactSyncProfile? fiscal, ContactSyncTarget? current,
        string marker, string? contactEmail)
    {
        var input = ClientBillingProfile.Read(client);
        var changes = new List<Change>();
        var fields = new Dictionary<string, object>(StringComparer.Ordinal);
        void Set(string key, string label, string? before, string? after)
        {
            if (string.IsNullOrWhiteSpace(after) || before == after) return;
            changes.Add(new(label, before ?? "", after));
            fields[key] = after;
        }

        var display = ClientBillingProfile.Value(input.DisplayName);
        if (IsGenericContactName(display)) throw new InvalidOperationException("Captura un nombre para mostrar propio de este cliente.");
        if (current == null || display != null)
        {
            var name = display ?? client.Name.Trim();
            if (current == null || HasContactMarker(current.DisplayName, marker))
                name = LevantamientoSurveyService.Clip(name, 100 - marker.Length - 3) + $" [{marker}]";
            Set("contact_name", "Nombre para mostrar", current?.DisplayName, name);
        }
        var kind = client.Type == ClientType.Fisica ? "individual" : "business";
        if (current == null || current.ContactKind.Length > 0 && current.ContactKind != kind)
        {
            fields["customer_sub_type"] = kind;
            changes.Add(new("Tipo de cliente", current?.ContactKind switch { "individual" => "Física", "business" => "Moral", _ => "" },
                client.Type == ClientType.Fisica ? "Física" : "Moral"));
        }
        if (current == null && client.Type == ClientType.Moral) fields["company_name"] = client.Name.Trim();

        var foreign = fiscal == null && LevantamientoSurveyService.NormalizeId(client.Rfc) == ForeignProvisionalContactRfc;
        var rfc = fiscal?.Rfc ?? (foreign ? ForeignProvisionalContactRfc : ProvisionalContactRfc);
        var treatment = foreign ? "non_mexico" : (input.TaxTreatment ??
            (current?.TaxTreatment is "home_country_mexico" or "border_region_mexico" ? current.TaxTreatment : "home_country_mexico"));
        if (current == null || fiscal != null) Set("tax_reg_no", "RFC", current?.Rfc, rfc);
        Set("tax_treatment", "Tratamiento de IVA", current?.TaxTreatment, treatment);
        if (fiscal != null)
        {
            Set("legal_name", "Nombre fiscal", current?.FiscalName, fiscal.LegalName);
            if (current == null || !SameContactRegime(current, fiscal))
            {
                changes.Add(new("Régimen fiscal", current?.TaxRegime ?? "", fiscal.RegimeCode));
                fields["tax_regime"] = fiscal.RegimeValue;
            }
        }

        Set("language_code", "Idioma", current?.Language, input.Language);
        if (input.PaymentDays is { } days && current?.PaymentDays != days.ToString(CultureInfo.InvariantCulture))
        {
            changes.Add(new("Plazo de pago (días)", current?.PaymentDays ?? "", days.ToString(CultureInfo.InvariantCulture)));
            fields["payment_terms"] = days;
        }

        var address = current == null ? new Dictionary<string, string>() : new Dictionary<string, string>(current.BillingAddress);
        var addressChanged = false;
        void SetAddress(string key, string label, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var before = address.GetValueOrDefault(key) ?? "";
            if (string.Equals(before, value, StringComparison.OrdinalIgnoreCase)
                || key == "country" && IsMexico(value) && IsMexico(before)) return;
            changes.Add(new(label, before, value));
            address[key] = value;
            if (key == "state") address.Remove("state_code");
            addressChanged = true;
        }

        var street = AddressValue(client.FiscalAddress);
        var sameAddress = street != null && string.Equals(street, client.Address?.Trim(), StringComparison.OrdinalIgnoreCase);
        var country = AddressValue(input.Country);
        SetAddress("country", "País fiscal", foreign ? country : "Mexico");
        SetAddress("address", "Calle fiscal", street);
        SetAddress("street2", "Complemento del domicilio", AddressValue(input.Street2));
        SetAddress("city", "Ciudad fiscal", AddressValue(input.City) ?? (sameAddress ? AddressValue(client.Municipality) : null));
        SetAddress("state", "Estado fiscal", AddressValue(input.State) ?? (sameAddress ? AddressValue(client.State) : null));
        SetAddress("zip", "Código postal fiscal", fiscal?.PostalCode);
        if (addressChanged) fields["billing_address"] = address;

        var people = BuildPeopleWrites(client, input, current, contactEmail, changes);
        if (current == null)
        {
            fields["contact_type"] = "customer";
            if (people.Count > 0)
                fields["contact_persons"] = people.Select(person => new Dictionary<string, object>(person.Fields)
                {
                    ["is_primary_contact"] = person.MakePrimary,
                    ["enable_portal"] = false
                }).ToArray();
        }
        return new(fields, changes, people);
    }

    private static List<PersonWrite> BuildPeopleWrites(Client client, ClientBillingProfile input, ContactSyncTarget? current,
        string? contactEmail, List<Change> changes)
    {
        var writes = new List<PersonWrite>();
        var hasStructuredName = !string.IsNullOrWhiteSpace(input.FirstName);
        var needsPrimaryData = hasStructuredName || !string.IsNullOrWhiteSpace(client.Phone);
        var existing = !needsPrimaryData ? null : contactEmail == null
            ? current?.People.FirstOrDefault(x => x.Primary) : FindSyncPerson(current, contactEmail);
        if (hasStructuredName || (current == null && contactEmail != null) || existing != null && !string.IsNullOrWhiteSpace(client.Phone))
        {
            var first = input.FirstName ?? ClientBillingProfile.Value(client.ContactName) ?? client.Name;
            var fields = new Dictionary<string, object>();
            void Add(string key, string label, string? before, string? after)
            {
                if (string.IsNullOrWhiteSpace(after) || string.Equals(before, after, StringComparison.OrdinalIgnoreCase)) return;
                changes.Add(new(label, before ?? "", after));
                fields[key] = after;
            }
            if (hasStructuredName || existing == null)
                Add("first_name", "Nombre(s) del contacto", existing?.FirstName, LevantamientoSurveyService.Clip(first, 100));
            Add("last_name", "Apellidos", existing?.LastName, input.LastName);
            Add("email", "Correo del contacto", existing?.Email, contactEmail);
            Add("phone", "Teléfono de contacto", existing?.Phone, client.Phone?.Trim());
            Add("mobile", "Móvil", existing?.Mobile, input.Mobile);
            var makePrimary = hasStructuredName || current == null;
            if (makePrimary && existing?.Primary != true && current != null)
                changes.Add(new("Contacto principal", current.People.FirstOrDefault(x => x.Primary)?.Email ?? current.Email, contactEmail ?? first));
            if (fields.Count > 0 || makePrimary && existing?.Primary != true)
                writes.Add(new(existing, fields, makePrimary));
        }

        var billingEmail = client.BillingEmail?.Trim();
        if (IsSyncEmail(billingEmail) && !string.Equals(billingEmail, contactEmail, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(billingEmail, current?.Email, StringComparison.OrdinalIgnoreCase)
            && FindSyncPerson(current, billingEmail!) == null)
        {
            changes.Add(new("Contacto de facturación", "", billingEmail!));
            writes.Add(new(null, new() { ["first_name"] = "Facturación", ["email"] = billingEmail! }, false));
        }
        return writes;
    }

    private static SyncPerson? FindSyncPerson(ContactSyncTarget? current, string email)
    {
        if (current == null) return null;
        var matches = current.People.Where(x => string.Equals(x.Email, email, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (matches.Length > 1)
            throw new InvalidOperationException("Zoho Books tiene varias personas de contacto con el mismo correo. Revisa el contacto antes de sincronizar.");
        return matches.SingleOrDefault();
    }

    private static bool IsSyncEmail(string? email) => email is { Length: <= 100 } && ClientCommunicationTemplates.IsEmail(email);

    private static string? AddressValue(string? text)
    {
        var value = ClientBillingProfile.Value(text);
        return CompactContactName(value) is "" or "PENDIENTE DE CONFIRMAR" or "SIN REGISTRAR" or "POR CONFIRMAR" ? null : value;
    }

    internal async Task UpdateContactForSyncAsync(ZohoBooksCredentials settings, ContactSyncTarget current,
        ContactWrite write, CancellationToken ct)
    {
        if (write.People.Any(p => p.Existing is { } person && !ZohoBooksCredentials.IsNumericId(person.Id)))
            throw new InvalidOperationException("Zoho Books no devolvió el ID de la persona de contacto que se actualizará.");
        if (write.Fields.Count > 0)
        {
            var fields = new Dictionary<string, object>(write.Fields)
            {
                ["contact_type"] = "customer"
            };
            fields.TryAdd("contact_name", current.DisplayName);
            await WriteZohoJsonAsync(settings, $"contacts/{current.Id}", fields, ct, "ZohoBooks.contacts.UPDATE", HttpMethod.Put);
        }
        foreach (var person in write.People)
        {
            var id = person.Existing?.Id;
            var fields = new Dictionary<string, object>(person.Fields) { ["contact_id"] = current.Id };
            if (id == null)
            {
                fields["enable_portal"] = false;
                var receipt = await WriteZohoJsonAsync(settings, "contacts/contactpersons", fields, ct, "ZohoBooks.contacts.CREATE");
                if (!receipt.TryGetProperty("contact_person", out var created) ||
                    !ZohoBooksCredentials.IsNumericId(id = ReadValue(created, "contact_person_id")))
                    throw new ZohoMutationException("Zoho recibió la solicitud de persona de contacto. Revisa la sincronización para recuperar el registro.", true);
            }
            else if (person.Fields.Count > 0)
            {
                fields.TryAdd("first_name", person.Existing!.FirstName);
                await WriteZohoJsonAsync(settings, $"contacts/contactpersons/{id}", fields, ct, "ZohoBooks.contacts.UPDATE", HttpMethod.Put);
            }
            if (person.MakePrimary && person.Existing?.Primary != true)
                await WriteZohoJsonAsync(settings, $"contacts/contactpersons/{id}/primary", null, ct, "ZohoBooks.contacts.CREATE");
        }
    }
}
