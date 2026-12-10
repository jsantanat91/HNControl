using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace HNControl.Web.Services;

public sealed record ZohoEstimateSnapshot(string Number, string Status, string CustomerName, byte[] PdfBytes)
{
    public string OrganizationId { get; init; } = "";
    public string DataCenter { get; init; } = "";
    public string CustomerId { get; init; } = "";
    public string ReferenceNumber { get; init; } = "";
}

public sealed partial class ZohoBooksEstimates(IHttpClientFactory clients, IConfiguration configuration, IServiceScopeFactory? scopes = null) : IDisposable
{
    public const string ClientName = "zoho-books";
    private const int MaxJsonBytes = 1024 * 1024;
    private const int MaxPdfBytes = 20 * 1024 * 1024;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private AccessToken? _token;

    public async Task<bool> IsConfiguredAsync(CancellationToken ct) => (await ReadSettingsAsync(ct)).IsConfigured;

    private async Task<ZohoBooksCredentials> ReadSettingsAsync(CancellationToken ct)
    {
        if (scopes is null) return ZohoBooksCredentials.FromEnvironment(configuration);
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ZohoBooksConnectionSettings>().ReadAsync(ct);
    }

    public Task<ZohoEstimateSnapshot> GetAsync(string estimateId, CancellationToken ct) => GetBoundEstimateAsync(estimateId, null, ct);

    internal async Task<ZohoEstimateSnapshot> GetBoundEstimateAsync(string estimateId, ZohoCustomerReference? expected, CancellationToken ct)
    {
        if (!ZohoBooksCredentials.IsNumericId(estimateId))
            throw new ArgumentException("Captura el ID numérico de la estimación de Zoho Books.", nameof(estimateId));
        var settings = await ReadSettingsAsync(ct);
        if (!settings.IsConfigured)
            throw new InvalidOperationException("Configura la conexión a Zoho Books para trabajar con estimaciones.");
        if (expected != null && (expected.OrganizationId != settings.OrganizationId || expected.DataCenter != settings.DataCenter))
            throw new InvalidOperationException("Conecta la organización original de Zoho Books para continuar.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        using var client = clients.CreateClient(ClientName);
        var endpoint = new Uri(settings.ApiRoot, $"estimates/{estimateId}?organization_id={settings.OrganizationId}");
        try
        {
            using var detail = await GetAsync(client, settings, endpoint, "application/json", deadline.Token);
            using var data = JsonDocument.Parse(await ReadLimitedAsync(detail.Content, MaxJsonBytes, deadline.Token));
            var root = data.RootElement;
            if (ReadValue(root, "code") != "0" || !root.TryGetProperty("estimate", out var estimate)
                || ReadValue(estimate, "estimate_id") != estimateId)
                throw new InvalidOperationException("Zoho Books no devolvió la estimación solicitada.");

            var number = ReadValue(estimate, "estimate_number");
            var status = ReadValue(estimate, "status").ToLowerInvariant();
            var customer = ReadValue(estimate, "customer_name");
            var customerId = ReadValue(estimate, "customer_id");
            if (expected != null && expected.CustomerId != customerId)
                throw new InvalidOperationException("La estimación pertenece a otro cliente de Zoho Books.");
            if (string.IsNullOrWhiteSpace(number) || string.IsNullOrWhiteSpace(status) || string.IsNullOrWhiteSpace(customer))
                throw new InvalidOperationException("Zoho Books devolvió una estimación sin número, estado o cliente.");

            var pdfEndpoint = new Uri(endpoint.AbsoluteUri + "&accept=pdf");
            using var pdf = await GetAsync(client, settings, pdfEndpoint, "application/pdf", deadline.Token);
            var bytes = await ReadLimitedAsync(pdf.Content, MaxPdfBytes, deadline.Token);
            if (!bytes.AsSpan().StartsWith("%PDF-"u8))
                throw new InvalidOperationException("Zoho Books no entregó un PDF válido para esta estimación.");

            return new(number, status, customer, bytes)
            {
                OrganizationId = settings.OrganizationId,
                DataCenter = settings.DataCenter,
                CustomerId = customerId,
                ReferenceNumber = ReadValue(estimate, "reference_number")
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("Zoho Books tardó en responder. Intenta sincronizar de nuevo.");
        }
        catch (HttpRequestException)
        {
            throw new InvalidOperationException("No se pudo comunicar con Zoho Books. Intenta sincronizar de nuevo.");
        }
        catch (IOException)
        {
            throw new InvalidOperationException("Se interrumpió la descarga de Zoho Books. Intenta sincronizar de nuevo.");
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("Zoho Books devolvió una respuesta con formato inesperado.");
        }
    }

    private async Task<HttpResponseMessage> GetAsync(HttpClient client, ZohoBooksCredentials settings, Uri endpoint, string accept, CancellationToken ct)
    {
        var token = await GetTokenAsync(client, settings, null, ct);
        var response = await SendGetAsync(client, endpoint, accept, token, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            var replacement = await GetTokenAsync(client, settings, token, ct);
            response = await SendGetAsync(client, endpoint, accept, replacement, ct);
        }

        if (response.IsSuccessStatusCode) return response;
        using (response)
            throw response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new InvalidOperationException("Verifica el permiso de lectura y el acceso a la organización en Zoho Books."),
                HttpStatusCode.NotFound => new ZohoRecordNotFoundException(),
                HttpStatusCode.TooManyRequests => new InvalidOperationException("Zoho Books alcanzó su límite de consultas. Intenta sincronizar más tarde."),
                _ => new InvalidOperationException($"Zoho Books rechazó la consulta (HTTP {(int)response.StatusCode}).")
            };
    }

    private sealed class ZohoRecordNotFoundException() : InvalidOperationException(
        "Zoho Books no encontró el registro en la organización configurada.");

    private static async Task<HttpResponseMessage> SendGetAsync(HttpClient client, Uri endpoint, string accept, string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Zoho-oauthtoken", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private async Task<string> GetTokenAsync(HttpClient client, ZohoBooksCredentials settings, string? rejected, CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_token is { } cached && cached.Revision == settings.Revision && cached.DataCenter == settings.DataCenter
                && cached.OrganizationId == settings.OrganizationId && cached.ClientId == settings.ClientId
                && cached.Value != rejected && cached.ExpiresAt > DateTimeOffset.UtcNow)
                return cached.Value;

            using var request = new HttpRequestMessage(HttpMethod.Post, settings.TokenEndpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["client_id"] = settings.ClientId,
                    ["client_secret"] = settings.ClientSecret,
                    ["refresh_token"] = settings.RefreshToken
                })
            };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new InvalidOperationException("Zoho Accounts limitó la renovación de credenciales. Intenta más tarde.");
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException("Zoho Accounts no autorizó la integración. Verifica la región y las credenciales.");

            using var data = JsonDocument.Parse(await ReadLimitedAsync(response.Content, MaxJsonBytes, ct));
            var value = ReadValue(data.RootElement, "access_token");
            if (value.Length == 0 || value.Any(c => c <= ' ' || c >= '\u007f'))
                throw new InvalidOperationException("Zoho Accounts no emitió un token. Verifica la región y las credenciales.");

            var apiDomain = ReadValue(data.RootElement, "api_domain");
            if (!Uri.TryCreate(apiDomain, UriKind.Absolute, out var domain)
                || !string.Equals(domain.AbsoluteUri, settings.ApiRoot.GetLeftPart(UriPartial.Authority) + "/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("La región de Zoho Accounts no coincide con la región de Zoho Books configurada.");

            var seconds = int.TryParse(ReadValue(data.RootElement, "expires_in"), out var expires) ? expires : 3600;
            _token = new AccessToken(value, DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(seconds - 60L, 0, 3600)),
                settings.Revision, settings.DataCenter, settings.OrganizationId, settings.ClientId);
            return value;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength > maxBytes)
            throw new InvalidOperationException("La respuesta de Zoho Books excede el tamaño admisible.");

        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int received;
        while ((received = await stream.ReadAsync(chunk.AsMemory(), ct)) != 0)
        {
            if (buffer.Length + received > maxBytes)
                throw new InvalidOperationException("La respuesta de Zoho Books excede el tamaño admisible.");
            buffer.Write(chunk, 0, received);
        }
        return buffer.ToArray();
    }

    private static string ReadValue(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var property)) return "";
        return property.ValueKind switch
        {
            JsonValueKind.String => property.GetString() ?? "",
            JsonValueKind.Number => property.GetRawText(),
            _ => ""
        };
    }

    public void Dispose() => _tokenLock.Dispose();

    private sealed record AccessToken(string Value, DateTimeOffset ExpiresAt, Guid Revision, string DataCenter, string OrganizationId, string ClientId);
}
