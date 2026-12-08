using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace HNControl.Web.Services;

public sealed class SupportTicketsApi(HttpClient http, IConfiguration config)
{
    public const string KeyHeader = "X-HN-Support-Key";
    public const string DefaultUrl = "https://support.hubnet-solutions.net";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Uri? root = ReadRoot(config);
    private readonly string? key = ReadKey(config);

    public static readonly IReadOnlyList<string> Statuses = ["OPEN", "IN_PROGRESS", "WAITING", "RESOLVED", "CLOSED"];
    public static readonly IReadOnlyList<string> Priorities = ["LOW", "MEDIUM", "HIGH", "URGENT"];
    public static readonly IReadOnlyList<string> Categories = ["Soporte técnico", "Incidencia", "Accesos y cuentas", "Facturación", "Solicitud de servicio", "Otro"];

    public bool IsConfigured => root is not null && key is not null;

    public sealed record Ticket(long Id, string Number, string Subject, string? Category, string Status, string Priority,
        DateTimeOffset? CreatedAt, DateTimeOffset? UpdatedAt, string? AssigneeName, string? ServiceName,
        DateTimeOffset? SiteVisitAt, string? CustomerName, string? CustomerEmail);
    public sealed record Pagination(int Page, int PageSize, int Total, int TotalPages);
    public sealed record TicketList(IReadOnlyList<Ticket> Tickets, Pagination Pagination);
    public sealed record Message(long Id, string? AuthorName, string? SenderType, string Body, DateTimeOffset? CreatedAt);
    public sealed record TicketDetail(Ticket Ticket, IReadOnlyList<Message> Messages, bool MessagesTruncated);
    public sealed record CreatedTicket(Ticket Ticket, bool Reused);
    public sealed record CreateRequest(string Subject, string Description, string Category, string Priority, string ContactId,
        Guid? ServiceId, string ActorName);
    public sealed record Contact(string? Name, string? Email, string? Phone, string? Role);
    private sealed record ContactList(IReadOnlyList<Contact> Contacts);

    public Uri? TicketUrl(long ticketId) => root is not null && ticketId > 0 ? new Uri(root, $"admin?ticket={ticketId}") : null;

    public async Task<IReadOnlyList<Contact>> ContactsAsync(Guid clientId, CancellationToken ct)
    {
        const string failure = "No se pudieron consultar los contactos de HN Support. Vuelve a intentar.";
        var list = await SendAsync<ContactList>(HttpMethod.Get, $"{ClientPath(clientId)}/contacts", ct, failure: failure);
        return list.Contacts ?? throw new SupportTicketsException(failure);
    }

    public async Task<TicketList> ListAsync(Guid clientId, int page, string? status, CancellationToken ct)
    {
        var query = QueryString.Create(new Dictionary<string, string?>
        {
            ["page"] = page.ToString(System.Globalization.CultureInfo.InvariantCulture), ["pageSize"] = "12", ["status"] = status
        });
        var row = await SendAsync<TicketList>(HttpMethod.Get, PathFor(clientId) + query, ct);
        if (row.Tickets is null || row.Pagination is not { TotalPages: >= 1 } pages || row.Tickets.Any(x => !IsTicket(x))
            || pages.Page != Math.Min(page, pages.TotalPages))
            throw new SupportTicketsException("Support devolvió un listado inválido. Actualiza la consulta.");
        return row;
    }

    public async Task<TicketDetail> ReadAsync(Guid clientId, long ticketId, CancellationToken ct)
    {
        if (ticketId <= 0) throw new ArgumentOutOfRangeException(nameof(ticketId));
        var detail = await SendAsync<TicketDetail>(HttpMethod.Get, $"{PathFor(clientId)}/{ticketId}", ct);
        if (!IsTicket(detail.Ticket) || detail.Ticket.Id != ticketId || detail.Messages is null)
            throw new SupportTicketsException("Support no devolvió el ticket solicitado.");
        return detail;
    }

    public async Task<CreatedTicket> CreateAsync(Guid clientId, Guid requestId, CreateRequest input, CancellationToken ct)
    {
        if (requestId == Guid.Empty) throw new ArgumentException("Se requiere un identificador de la solicitud.", nameof(requestId));
        var result = await SendAsync<CreatedTicket>(HttpMethod.Post, PathFor(clientId), ct, input, requestId);
        if (!IsTicket(result.Ticket)) throw new SupportTicketsException("Support no confirmó el folio. Reintenta con este mismo formulario.");
        return result;
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, CancellationToken ct, CreateRequest? input = null,
        Guid? requestId = null, string? failure = null)
    {
        if (root is null || key is null) throw new SupportTicketsException("La conexión con HN Support está pendiente de configuración.");
        using var request = new HttpRequestMessage(method, new Uri(root, path));
        request.Headers.Add(KeyHeader, key);
        request.Headers.Accept.ParseAdd("application/json");
        if (requestId.HasValue) request.Headers.Add("Idempotency-Key", requestId.Value.ToString());
        if (input is not null) request.Content = JsonContent.Create(input, options: Json);
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new SupportTicketsException("No se encontró el vínculo de este cliente o el ticket en Support. Verifica la sincronización del directorio.", true);
            if (response.StatusCode == HttpStatusCode.Conflict)
                throw new SupportTicketsException(failure is not null
                    ? "Verifica que la empresa esté activa en el directorio de HN Support y vuelve a intentar."
                    : "Support rechazó el contacto, el servicio o una solicitud ya usada. Verifica el directorio y el folio antes de reintentar.");
            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
                throw new SupportTicketsException("Support requiere una credencial de integración válida.");
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "application/json")
                throw new SupportTicketsException(failure ?? Failure(method));
            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new SupportTicketsException(failure ?? Failure(method));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or JsonException or NotSupportedException)
        {
            throw new SupportTicketsException(failure ?? Failure(method));
        }
    }

    private static bool IsTicket(Ticket? ticket) => ticket is { Id: > 0 } && !string.IsNullOrWhiteSpace(ticket.Number)
        && !string.IsNullOrWhiteSpace(ticket.Subject);

    private static string PathFor(Guid clientId) => $"{ClientPath(clientId)}/tickets";

    private static string ClientPath(Guid clientId) => clientId != Guid.Empty
        ? $"api/integrations/control/clients/{clientId:D}" : throw new ArgumentException("El cliente es inválido.", nameof(clientId));

    private static string Failure(HttpMethod method) => method == HttpMethod.Post
        ? "Support no confirmó el alta. Conservamos este formulario para que puedas reintentar con la misma solicitud."
        : "No se pudieron consultar los tickets de HN Support. Vuelve a intentar.";

    private static Uri? ReadRoot(IConfiguration config)
    {
        var value = config["SupportTickets:BaseUrl"]?.Trim();
        if (string.IsNullOrEmpty(value)) value = DefaultUrl;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            && uri.AbsolutePath == "/" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 ? uri : null;
    }

    private static string? ReadKey(IConfiguration config)
    {
        var key = config["SupportTickets:ApiKey"]?.Trim();
        if (string.IsNullOrEmpty(key)) key = config["SupportIntegration:ApiKey"]?.Trim();
        return key is { Length: >= 32 and <= 512 } && key.All(c => c is >= '!' and <= '~') ? key : null;
    }
}

public sealed class SupportTicketsException(string message, bool notFound = false) : InvalidOperationException(message)
{
    public bool NotFound { get; } = notFound;
}
