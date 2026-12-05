using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.RegularExpressions;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Pages.Clients;

[Authorize(Policy = "EmployeeOnly")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SupportModel(ApplicationDbContext db, IActionAccessService actions, SupportTicketsApi support) : PageModel
{
    public Client Client { get; private set; } = default!;
    public SupportTicketsApi.TicketList? List { get; private set; }
    public SupportTicketsApi.TicketDetail? Detail { get; private set; }
    public bool CanCreate { get; private set; }
    public bool Configured => support.IsConfigured;
    public bool NewTicket { get; private set; }
    public IReadOnlyList<ContactOption> Contacts { get; private set; } = [];
    public IReadOnlyList<ServiceOption> Services { get; private set; } = [];
    public Uri? SupportUrl => Detail is not null ? support.TicketUrl(Detail.Ticket.Id) : null;
    public string? Error { get; private set; }
    [TempData] public string? SupportNotice { get; set; }
    [BindProperty(SupportsGet = true)] public bool Fragment { get; set; }
    [BindProperty(SupportsGet = true), Range(1, 5000)] public int PageNumber { get; set; } = 1;
    [BindProperty(SupportsGet = true), StringLength(20)] public string? Status { get; set; }
    [BindProperty] public TicketInput Input { get; set; } = new();

    public sealed record ContactOption(string Id, string Name, string Email);
    public sealed record ServiceOption(Guid Id, string Name);

    public sealed class TicketInput
    {
        public Guid RequestId { get; set; }
        [Required(ErrorMessage = "Selecciona el contacto que recibirá el folio."), StringLength(36)] public string ContactId { get; set; } = "";
        public Guid? ServiceId { get; set; }
        [Required(ErrorMessage = "Escribe el asunto."), StringLength(300)] public string Subject { get; set; } = "";
        [Required(ErrorMessage = "Describe lo ocurrido."), StringLength(20000)] public string Description { get; set; } = "";
        [Required, StringLength(60)] public string Category { get; set; } = "Soporte técnico";
        [Required, StringLength(12)] public string Priority { get; set; } = "MEDIUM";
    }

    public async Task<IActionResult> OnGetAsync(Guid id, long? ticketId, bool newTicket, CancellationToken ct)
    {
        var blocked = await LoadClientAsync(id, ct);
        if (blocked is not null) return blocked;
        if (!Configured) return Render();
        if (newTicket)
        {
            if (!CanCreate) return Forbid();
            Input.RequestId = Guid.NewGuid();
            await LoadOptionsAsync(ct);
            if (Contacts.Count == 1) Input.ContactId = Contacts[0].Id;
            return Render();
        }
        if (!ModelState.IsValid || (Status is not null && !SupportTicketsApi.Statuses.Contains(Status)) || ticketId <= 0)
            return BadRequest("La consulta de tickets no es válida.");

        try
        {
            if (ticketId is { } ticket) Detail = await support.ReadAsync(id, ticket, ct);
            else List = await support.ListAsync(id, PageNumber, Status, ct);
        }
        catch (SupportTicketsException ex)
        {
            if (ex.NotFound && ticketId.HasValue) return NotFound();
            Error = ex.Message;
        }
        return Render();
    }

    public async Task<IActionResult> OnPostCreateAsync(Guid id, CancellationToken ct)
    {
        var blocked = await LoadClientAsync(id, ct);
        if (blocked is not null) return blocked;
        if (!CanCreate) return Forbid();
        if (!Configured) return Render();
        await LoadOptionsAsync(ct);
        if (Input.RequestId == Guid.Empty) return BadRequest("Abre un formulario de alta de ticket válido.");
        if (!Contacts.Any(x => x.Id == Input.ContactId)) ModelState.AddModelError("Input.ContactId", "El contacto debe pertenecer a este cliente y tener correo válido.");
        if (Input.ServiceId.HasValue && !Services.Any(x => x.Id == Input.ServiceId))
            ModelState.AddModelError("Input.ServiceId", "El servicio debe estar activo y asignado a este cliente.");
        if (!SupportTicketsApi.Categories.Contains(Input.Category) || !SupportTicketsApi.Priorities.Contains(Input.Priority))
            ModelState.AddModelError(string.Empty, "Revisa la categoría y la prioridad del ticket.");
        if (!ModelState.IsValid) return Render();

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var employee = await db.EmployeeProfiles.AsNoTracking().Where(x => x.UserId == userId)
            .Select(x => x.FullName).FirstOrDefaultAsync(ct);
        var actor = LevantamientoSurveyService.Clip(employee ?? User.Identity?.Name ?? "HN Control", 160);
        try
        {
            var created = await support.CreateAsync(id, Input.RequestId, new(Input.Subject.Trim(), Input.Description.Trim(), Input.Category,
                Input.Priority, Input.ContactId, Input.ServiceId, actor), ct);
            SupportNotice = created.Reused ? $"Se recuperó el folio {created.Ticket.Number}." : $"Ticket {created.Ticket.Number} abierto en HN Support.";
            return RedirectToPage(new { id, ticketId = created.Ticket.Id, fragment = Fragment ? true : (bool?)null });
        }
        catch (SupportTicketsException ex) { Error = ex.Message; return Render(); }
    }

    private async Task<IActionResult?> LoadClientAsync(Guid id, CancellationToken ct)
    {
        var client = await db.Clients.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && !x.IsTemporaryLead, ct);
        if (client is null) return NotFound();
        var admin = AppRoles.IsGlobalAdmin(User);
        var canViewAll = admin || await actions.HasActionAsync(User, AppActions.ClientsView);
        var actorId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!canViewAll && (string.IsNullOrEmpty(actorId) || !string.Equals(client.OwnerUserId, actorId, StringComparison.OrdinalIgnoreCase)
            || !await actions.HasActionAsync(User, AppActions.ClientsViewOwn))) return Forbid();
        Client = client;
        CanCreate = client.IsActive && (admin || await actions.HasActionAsync(User, AppActions.ClientsEdit));
        return null;
    }

    private async Task LoadOptionsAsync(CancellationToken ct)
    {
        NewTicket = true;
        var entries = await db.ClientContacts.AsNoTracking().Where(x => x.ClientId == Client.Id)
            .OrderByDescending(x => x.IsPrimary).ThenBy(x => x.Id).ToListAsync(ct);
        var contacts = entries.Where(x => IsSupportEmail(x.Email?.Trim()))
            .Select(x => new ContactOption(x.Id.ToString(), x.Name, x.Email.Trim())).ToList();
        var email = Client.Email?.Trim();
        var name = Client.ContactName?.Trim();
        if (IsSupportEmail(email) && !contacts.Any(x => string.Equals(x.Email, email, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(name) || string.Equals(x.Name.Trim(), name, StringComparison.OrdinalIgnoreCase))))
            contacts.Insert(0, new("main", string.IsNullOrWhiteSpace(name) ? Client.Name : name, email!));
        Contacts = contacts;
        Services = await db.ServiceInventoryItems.AsNoTracking().Where(x => x.ClientId == Client.Id && x.IsActive)
            .OrderBy(x => x.Name).ThenBy(x => x.Id).Select(x => new ServiceOption(x.Id, x.Name)).ToListAsync(ct);
    }

    private static bool IsSupportEmail(string? value) => value is { Length: > 0 and <= 256 }
        && Regex.IsMatch(value, @"\A[^\s@]+@[^\s@]+\.[^\s@]+\z", RegexOptions.CultureInvariant);

    private IActionResult Render()
    {
        if (!Fragment) return Page();
        Response.Headers["X-HN-Support-Fragment"] = "1";
        return Partial("_ClientSupportTickets", this);
    }

    public static string StatusName(string? status) => status switch
    {
        "OPEN" => "Abierto", "IN_PROGRESS" => "En atención", "WAITING" => "En espera",
        "RESOLVED" => "Resuelto", "CLOSED" => "Cerrado", _ => "Sin estado"
    };

    public static string PriorityName(string? priority) => priority switch
    {
        "LOW" => "Baja", "MEDIUM" => "Normal", "HIGH" => "Alta", "URGENT" => "Urgente", _ => "Sin prioridad"
    };

    public static string StatusStyle(string? status) => status switch
    {
        "RESOLVED" or "CLOSED" => "hn-ticket-ok", "WAITING" => "hn-ticket-wait", _ => "hn-ticket-open"
    };

    public static string DateTimeLabel(DateTimeOffset? date) => date.HasValue
        ? AppTime.ToMx(date.Value.UtcDateTime).ToString("dd/MM/yyyy HH:mm") : "—";
}
