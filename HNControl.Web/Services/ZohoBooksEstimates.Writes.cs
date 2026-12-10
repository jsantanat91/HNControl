using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace HNControl.Web.Services;

public sealed class ZohoEstimateDraft
{
    public string CustomerId { get; set; } = "";
    public DateOnly? ExpiryDate { get; set; }
    public string? Notes { get; set; }
    public string? Terms { get; set; }
    public List<ZohoEstimateLine> Lines { get; set; } = [];
    public ClientContactSelection Contacts { get; set; } = new();
}

public sealed class ZohoEstimateLine
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public decimal Quantity { get; set; } = 1;
    public decimal Rate { get; set; }
    public string? ItemId { get; set; }
    public string? TaxId { get; set; }
}

public sealed record ZohoEstimateCustomer(string Id, string Name, string Email, string CurrencyCode);

internal sealed record ZohoCustomerAccount(ZohoBooksCredentials Connection, ZohoEstimateCustomer Customer, string CurrencyId,
    IReadOnlySet<string> Emails, string Rfc, bool IsActive)
{
    public ZohoInvoiceFiscalProfile FiscalProfile { get; init; } = new("", "", "", "", new Dictionary<string, IReadOnlyList<string>>());
    public string CompanyName { get; init; } = "";
}

internal sealed record ZohoCustomerReference(string OrganizationId, string DataCenter, string CustomerId);

internal sealed record ZohoEstimateReceipt(string Id, string Number, string Status, string CustomerName, string CustomerId,
    string Reference);

internal sealed class ZohoMutationException(string message, bool mayHaveSucceeded) : InvalidOperationException(message)
{
    public bool MayHaveSucceeded { get; } = mayHaveSucceeded;
}

public sealed partial class ZohoBooksEstimates
{
    private static readonly JsonSerializerOptions WriteOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public async Task<IReadOnlyList<ZohoEstimateCustomer>> ListCustomersAsync(string? search, CancellationToken ct)
    {
        var settings = await RequireConnectionAsync(ct);
        return await ListCustomersAsync(settings, search, ct);
    }

    private async Task<IReadOnlyList<ZohoEstimateCustomer>> ListCustomersAsync(ZohoBooksCredentials settings, string? search, CancellationToken ct)
    {
        var term = LevantamientoSurveyService.Clip(search, 100);
        var filter = term.Length == 0 ? "" : $"&{(term.Contains('@') ? "email_contains" : "search_text")}={Uri.EscapeDataString(term)}";
        var result = await ReadZohoJsonAsync(settings,
            $"contacts?contact_type=customer&filter_by=Status.Active&per_page=30{filter}", ct);
        if (!result.TryGetProperty("contacts", out var rows) || rows.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Zoho Books no devolvió la lista de clientes.");
        return rows.EnumerateArray().Select(ReadCustomer)
            .Where(x => ZohoBooksCredentials.IsNumericId(x.Id) && x.Name.Length > 0)
            .DistinctBy(x => x.Id).Take(30).ToList();
    }

    internal static string RequireUniqueRfc(string? value)
    {
        var normalized = ValidOwnRfc(value);
        if (normalized.Length == 0)
            throw new InvalidOperationException("Captura en la ficha del cliente un RFC propio válido para verificar su cuenta en Zoho Books.");
        return normalized;
    }

    internal static string ValidOwnRfc(string? value)
    {
        var normalized = LevantamientoSurveyService.NormalizeId(value);
        return normalized is not ("XAXX010101000" or "XEXX010101000")
            && Regex.IsMatch(normalized, @"\A[A-ZÑ&]{3,4}[0-9]{6}[A-Z0-9]{3}\z", RegexOptions.CultureInvariant)
            ? normalized : "";
    }

    internal async Task<IReadOnlyList<ZohoEstimateCustomer>> FindCustomersByRfcAsync(string? clientRfc, string? search,
        string? email, string name, IReadOnlyList<ZohoCustomerReference> previous, CancellationToken ct)
    {
        var rfc = RequireUniqueRfc(clientRfc);
        var settings = await RequireConnectionAsync(ct);
        var term = LevantamientoSurveyService.Clip(search, 100);
        if (ZohoBooksCredentials.IsNumericId(term))
        {
            var account = await ReadCustomerAccountAsync(settings, term, ct);
            EnsureMatchingRfc(account, rfc);
            return [account.Customer];
        }

        // Zoho's list searches name, notes or primary email. Verify the RFC on the contact detail.
        var ids = new HashSet<string>(StringComparer.Ordinal);
        string[] searchTerms = [term];
        if (term.Length == 0)
        {
            ids.UnionWith(previous.Where(x => x.OrganizationId == settings.OrganizationId && x.DataCenter == settings.DataCenter
                && ZohoBooksCredentials.IsNumericId(x.CustomerId)).Select(x => x.CustomerId));
            searchTerms = [rfc, email ?? "", name];
        }
        foreach (var query in searchTerms.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var candidates = await ListCustomersAsync(settings, query, ct);
            ids.UnionWith(candidates.Select(x => x.Id));
        }
        if (ids.Count > 20)
            throw new InvalidOperationException("La búsqueda devolvió muchos clientes. Refina el nombre o correo en Zoho, o verifica su ID numérico.");

        var matches = new List<ZohoEstimateCustomer>();
        foreach (var batch in ids.Chunk(4))
        {
            var accounts = await Task.WhenAll(batch.Select(id => ReadCandidateAsync(settings, id, ct)));
            foreach (var account in accounts)
                if (account is { IsActive: true } && rfc == account.Rfc) matches.Add(account.Customer);
        }
        return matches;
    }

    internal async Task<ZohoCustomerAccount> GetVerifiedCustomerAsync(string id, string? clientRfc, string? organizationId,
        string? dataCenter, CancellationToken ct)
    {
        var rfc = RequireUniqueRfc(clientRfc);
        var settings = await RequireConnectionAsync(ct, organizationId, dataCenter);
        var account = await ReadCustomerAccountAsync(settings, id, ct);
        EnsureMatchingRfc(account, rfc);
        return account;
    }

    private static void EnsureMatchingRfc(ZohoCustomerAccount account, string rfc)
    {
        if (!account.IsActive)
            throw new InvalidOperationException("El contacto debe estar activo en Zoho Books para usar su cuenta.");
        if (account.Rfc != rfc)
            throw new InvalidOperationException("El RFC del cliente en Zoho Books debe coincidir con el RFC registrado en HN Control.");
    }

    private async Task<ZohoCustomerAccount?> ReadCandidateAsync(ZohoBooksCredentials settings, string id, CancellationToken ct)
    {
        try { return await ReadCustomerAccountAsync(settings, id, ct); }
        catch (ZohoRecordNotFoundException) { return null; }
    }

    private async Task<ZohoCustomerAccount> ReadCustomerAccountAsync(ZohoBooksCredentials settings, string id, CancellationToken ct)
    {
        if (!ZohoBooksCredentials.IsNumericId(id))
            throw new InvalidOperationException("Selecciona un cliente de Zoho Books.");
        var root = await ReadZohoJsonAsync(settings, $"contacts/{id}", ct);
        if (!root.TryGetProperty("contact", out var contact)
            || !string.Equals(ReadValue(contact, "contact_id"), id, StringComparison.Ordinal)
            || !string.Equals(ReadValue(contact, "contact_type"), "customer", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("El contacto seleccionado debe pertenecer al catálogo de clientes de Zoho Books.");

        var customer = ReadCustomer(contact);
        var emails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (ClientCommunicationTemplates.IsEmail(customer.Email)) emails.Add(customer.Email);
        if (contact.TryGetProperty("contact_persons", out var people) && people.ValueKind == JsonValueKind.Array)
        {
            foreach (var person in people.EnumerateArray())
            {
                var address = ReadValue(person, "email").Trim();
                if (ClientCommunicationTemplates.IsEmail(address)) emails.Add(address);
            }
        }
        return new(settings, customer, ReadValue(contact, "currency_id"), emails,
            LevantamientoSurveyService.NormalizeId(ReadValue(contact, "tax_reg_no")),
            string.Equals(ReadValue(contact, "status"), "active", StringComparison.OrdinalIgnoreCase))
            { FiscalProfile = ReadInvoiceFiscalProfile(contact), CompanyName = ReadValue(contact, "company_name") };
    }

    internal async Task<ZohoEstimateReceipt> CreateDraftAsync(ZohoCustomerAccount account, ZohoEstimateDraft draft,
        string reference, CancellationToken ct)
    {
        var root = await WriteZohoJsonAsync(account.Connection, "estimates?send=false", new
        {
            customer_id = account.Customer.Id,
            currency_id = OptionalId(account.CurrencyId),
            reference_number = reference,
            expiry_date = draft.ExpiryDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            notes = OptionalText(draft.Notes),
            terms = OptionalText(draft.Terms),
            line_items = draft.Lines.Select(line => new
            {
                item_id = OptionalId(line.ItemId),
                tax_id = OptionalId(line.TaxId),
                name = OptionalText(line.Name),
                description = OptionalText(line.Description),
                quantity = line.Quantity,
                rate = line.Rate
            }).ToArray()
        }, ct);
        if (!root.TryGetProperty("estimate", out var estimate) || !TryReadReceipt(estimate, out var receipt)
            || receipt.CustomerId != account.Customer.Id || receipt.Reference != reference)
            throw new ZohoMutationException("Zoho Books recibió la solicitud. Sincroniza el expediente para confirmar el folio.", true);
        return receipt;
    }

    internal async Task<ZohoEstimateReceipt?> FindDraftAsync(string reference, string customerId, string organizationId,
        string dataCenter, CancellationToken ct)
    {
        var settings = await RequireConnectionAsync(ct, organizationId, dataCenter);
        var root = await ReadZohoJsonAsync(settings,
            $"estimates?reference_number={Uri.EscapeDataString(reference)}&customer_id={customerId}&per_page=20", ct);
        if (!root.TryGetProperty("estimates", out var estimates) || estimates.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Zoho Books no devolvió la búsqueda por referencia.");
        var matches = new List<ZohoEstimateReceipt>();
        foreach (var value in estimates.EnumerateArray())
            if (TryReadReceipt(value, out var item) && item.Reference == reference && item.CustomerId == customerId)
                matches.Add(item);
        return matches.Count switch
        {
            0 => null,
            1 => matches[0],
            _ => throw new InvalidOperationException("Zoho Books tiene varias estimaciones con la misma referencia. Revisa los registros antes de continuar.")
        };
    }

    internal async Task<ZohoEstimateReceipt> GetReceiptAsync(ZohoBooksCredentials settings, string estimateId,
        CancellationToken ct)
    {
        if (!ZohoBooksCredentials.IsNumericId(estimateId)) throw new InvalidOperationException("Falta sincronizar la estimación.");
        var root = await ReadZohoJsonAsync(settings, $"estimates/{estimateId}", ct);
        if (!root.TryGetProperty("estimate", out var value) || !TryReadReceipt(value, out var estimate) || estimate.Id != estimateId)
            throw new InvalidOperationException("Zoho Books no devolvió la estimación solicitada.");
        return estimate;
    }

    internal async Task SendEstimateAsync(ZohoBooksCredentials settings, string estimateId, ClientContactRoute recipients,
        CancellationToken ct)
    {
        if (!ZohoBooksCredentials.IsNumericId(estimateId)) throw new InvalidOperationException("Falta sincronizar la estimación.");
        await WriteZohoJsonAsync(settings, $"estimates/{estimateId}/email", new
        {
            to_mail_ids = new[] { recipients.Primary.Email },
            cc_mail_ids = ClientContactRouting.Copies(recipients, []),
            send_from_org_email_id = true
        }, ct);
    }

    private async Task<ZohoBooksCredentials> RequireConnectionAsync(CancellationToken ct, string? organizationId = null,
        string? dataCenter = null)
    {
        var current = await ReadSettingsAsync(ct);
        if (!current.IsConfigured) throw new InvalidOperationException("Configura Zoho Books para continuar.");
        if (organizationId != null && (organizationId != current.OrganizationId || dataCenter != current.DataCenter))
            throw new InvalidOperationException("Conecta la organización original de Zoho Books de este expediente.");
        return current;
    }

    private async Task<JsonElement> ReadZohoJsonAsync(ZohoBooksCredentials settings, string endpoint, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var client = clients.CreateClient(ClientName);
        try
        {
            using var response = await GetAsync(client, settings, WriteEndpoint(settings, endpoint), "application/json", deadline.Token);
            using var body = JsonDocument.Parse(await ReadLimitedAsync(response.Content, MaxJsonBytes, deadline.Token));
            if (ReadValue(body.RootElement, "code") != "0")
                throw new InvalidOperationException("Zoho Books rechazó la consulta. Revisa la organización y los permisos de lectura.");
            return body.RootElement.Clone();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("Zoho Books tardó en responder. Intenta consultar de nuevo.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
        {
            throw new InvalidOperationException("No se pudo leer la respuesta de Zoho Books. Intenta consultar de nuevo.");
        }
    }

    private async Task<JsonElement> WriteZohoJsonAsync(ZohoBooksCredentials settings, string endpoint, object? value,
        CancellationToken ct, string scope = "ZohoBooks.estimates.CREATE", HttpMethod? method = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        using var client = clients.CreateClient(ClientName);
        string token;
        try { token = await GetTokenAsync(client, settings, null, deadline.Token); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException or InvalidOperationException)
        {
            throw new ZohoMutationException("No se pudo autorizar la solicitud en Zoho Books. Revisa la conexión e inténtalo de nuevo.", false);
        }
        try
        {
            using var request = new HttpRequestMessage(method ?? HttpMethod.Post, WriteEndpoint(settings, endpoint))
            {
                Content = value is null ? null : JsonContent.Create(value, options: WriteOptions)
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Zoho-oauthtoken", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var result = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (result.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new ZohoMutationException($"Zoho Books no autorizó el cambio. Renueva el token con el permiso {scope}.", false);
            if (result.StatusCode == HttpStatusCode.TooManyRequests)
                throw new ZohoMutationException("Zoho Books alcanzó su límite de solicitudes. Intenta más tarde.", false);

            using var body = JsonDocument.Parse(await ReadLimitedAsync(result.Content, MaxJsonBytes, deadline.Token));
            var root = body.RootElement;
            var code = ReadValue(root, "code");
            if (result.IsSuccessStatusCode && code == "0") return root.Clone();
            if (result.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableContent
                && int.TryParse(code, out var errorCode) && errorCode != 0)
            {
                var message = LevantamientoSurveyService.Clip(ReadValue(root, "message"), 240);
                throw new ZohoMutationException(message.Length > 0 ? $"Zoho Books rechazó la solicitud. {message}" :
                    $"Zoho Books rechazó la solicitud con el código {errorCode}.", false);
            }
            throw new ZohoMutationException("Zoho Books no confirmó la operación. Sincroniza el expediente antes de continuar.", true);
        }
        catch (Exception ex) when (ex is not ZohoMutationException
            && ex is HttpRequestException or IOException or JsonException or OperationCanceledException or InvalidOperationException)
        {
            throw new ZohoMutationException("La comunicación se interrumpió durante la operación. Sincroniza el expediente antes de continuar.", true);
        }
    }

    private static Uri WriteEndpoint(ZohoBooksCredentials settings, string path) =>
        new(settings.ApiRoot, path + (path.Contains('?') ? "&" : "?") + "organization_id=" + settings.OrganizationId);

    private static ZohoEstimateCustomer ReadCustomer(JsonElement value) =>
        new(ReadValue(value, "contact_id"), ReadValue(value, "contact_name").Trim(), ReadValue(value, "email").Trim(),
            ReadValue(value, "currency_code").Trim());

    private static bool TryReadReceipt(JsonElement value, out ZohoEstimateReceipt receipt)
    {
        receipt = new(ReadValue(value, "estimate_id"), ReadValue(value, "estimate_number"), ReadValue(value, "status").ToLowerInvariant(),
            ReadValue(value, "customer_name"), ReadValue(value, "customer_id"), ReadValue(value, "reference_number"));
        return ZohoBooksCredentials.IsNumericId(receipt.Id) && ZohoBooksCredentials.IsNumericId(receipt.CustomerId)
            && receipt.Number.Length > 0 && receipt.Status.Length > 0 && receipt.CustomerName.Length > 0;
    }

    private static string? OptionalText(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    private static string? OptionalId(string? text) => ZohoBooksCredentials.IsNumericId(text?.Trim()) ? text!.Trim() : null;
}
