using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace HNControl.Web.Pages.Admin.SystemPages;

[Authorize(Roles = AppRoles.Admin + "," + AppRoles.SuperAdmin)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class WhatsAppModel(WhatsAppInbox inbox, ApplicationDbContext db, ISecretProtector protector) : PageModel
{
    [TempData] public string? Notice { get; set; }
    [TempData] public string? Error { get; set; }
    public string Search { get; private set; } = "";
    public bool OpenOnly { get; private set; }
    public bool Ready { get; private set; }
    public int Current { get; private set; }
    public bool HasNext { get; private set; }
    public List<WhatsAppEntry> Contacts { get; private set; } = [];
    public WhatsAppEntry? Selected { get; private set; }
    public List<WhatsAppEntry> History { get; private set; } = [];

    public string Body(WhatsAppEntry item) => protector.Unprotect(item.BodyProtected) is { Length: > 0 } text
        ? text : "Mensaje no disponible";

    public static string Label(WhatsAppEntry m) => m.DisplayName.Length > 0 ? m.DisplayName :
        m.Username.Length > 0 ? "@" + m.Username : m.Phone.Length > 0 ? "+" + m.Phone : "Contacto sin número";

    public async Task<IActionResult> OnGetAsync(string? q, bool open, Guid? chat, int p = 1, CancellationToken ct = default)
    {
        Search = q?.Trim() ?? "";
        OpenOnly = open;
        Current = Math.Clamp(p, 1, 100000);
        var cfg = await inbox.AccountAsync(ct);
        if (cfg == null) return Page();
        var scope = WhatsAppInbox.Scope(cfg);
        try
        {
            Ready = cfg.WhatsAppEnabled && !string.IsNullOrWhiteSpace(cfg.WhatsAppApiKeyProtected)
                && !string.IsNullOrWhiteSpace(cfg.WhatsAppWebhookVerifyToken)
                && await db.WhatsAppWebhookKeys.AnyAsync(x => x.Scope == scope, ct);
            var query = inbox.Latest(scope);
            if (open)
            {
                var cutoff = DateTime.UtcNow.AddHours(-24);
                query = query.Where(x => x.AtUtc > cutoff);
            }
            if (Search.Length > 0)
            {
                var term = Search.TrimStart('@', '+').ToLowerInvariant();
                query = Search.StartsWith('@') ? query.Where(x => x.Username.ToLower().Contains(term))
                    : query.Where(x => x.Username.ToLower().Contains(term) || x.DisplayName.ToLower().Contains(term)
                        || x.Contact.ToLower().Contains(term) || x.Phone.Contains(term));
            }
            Contacts = await query.OrderByDescending(x => x.AtUtc).ThenBy(x => x.Id)
                .Skip((Current - 1) * 20).Take(21).ToListAsync(ct);
            HasNext = Contacts.Count > 20;
            if (HasNext) Contacts.RemoveAt(20);
            if (chat.HasValue)
            {
                var source = await inbox.Messages(scope).SingleOrDefaultAsync(m => m.Id == chat && !m.Outbound, ct);
                if (source == null) return NotFound();
                History = await inbox.Messages(scope).Where(x => x.Contact == source.Contact)
                    .OrderByDescending(x => x.AtUtc).ThenByDescending(x => x.Id).Take(100).ToListAsync(ct);
                Selected = History.FirstOrDefault(x => !x.Outbound) ?? source;
                History.Reverse();
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            Error = "Falta instalar el esquema de la bandeja de WhatsApp. Revisa los permisos de la base de datos.";
        }
        return Page();
    }

    public async Task<IActionResult> OnPostReplyAsync(Guid chat, string? message, string? q, bool open, int p, CancellationToken ct)
    {
        var cfg = await inbox.AccountAsync(ct);
        if (cfg?.WhatsAppEnabled != true) return BadRequest();
        try
        {
            await inbox.ReplyAsync(WhatsAppInbox.Scope(cfg), chat, message?.Trim() ?? "", ct);
            Notice = "Meta aceptó tu respuesta.";
        }
        catch (InvalidOperationException ex) { Error = ex.Message; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or DbUpdateException)
        {
            Error = "No se pudo confirmar el registro. Revisa WhatsApp antes de volver a enviar.";
        }
        return RedirectToPage(new { chat, q, open, p });
    }
}
