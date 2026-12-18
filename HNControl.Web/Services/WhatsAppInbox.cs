using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HNControl.Web.Data;
using HNControl.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Services;

public sealed class WhatsAppInbox(ApplicationDbContext db, ISecretProtector protector, MetaWhatsAppSender sender)
{
    public static async Task EnsureSchemaAsync(ApplicationDbContext db)
    {
        using var stream = typeof(WhatsAppInbox).Assembly.GetManifestResourceStream("HNControl.Web.Sql.20261218_whatsapp_inbox.sql")
            ?? throw new InvalidOperationException("Falta el esquema de WhatsApp.");
        using var reader = new StreamReader(stream);
        await db.Database.ExecuteSqlRawAsync(await reader.ReadToEndAsync());
    }

    public static string Scope(SystemConfiguration cfg) => $"{cfg.WhatsAppWabaId.Trim()}:{cfg.WhatsAppGatewayUrl.Trim()}";

    public Task<SystemConfiguration?> AccountAsync(CancellationToken ct) =>
        db.SystemConfigurations.AsNoTracking().OrderByDescending(x => x.UpdatedAt).FirstOrDefaultAsync(ct);

    public static bool Signed(byte[] body, string signature, string secret)
    {
        if (string.IsNullOrWhiteSpace(secret) || signature.Length != 71 || !signature.StartsWith("sha256=", StringComparison.Ordinal)) return false;
        try
        {
            return CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body),
                Convert.FromHexString(signature[7..]));
        }
        catch (FormatException) { return false; }
    }

    public async Task<bool> AcceptAsync(SystemConfiguration cfg, byte[] body, string signature, CancellationToken ct)
    {
        if (!cfg.WhatsAppEnabled || string.IsNullOrWhiteSpace(cfg.WhatsAppGatewayUrl) || string.IsNullOrWhiteSpace(cfg.WhatsAppWabaId)) return false;
        var scope = Scope(cfg);
        var key = await db.WhatsAppWebhookKeys.AsNoTracking().SingleOrDefaultAsync(x => x.Scope == scope, ct);
        if (key == null || !Signed(body, signature, protector.Unprotect(key.SecretProtected))) return false;
        using var doc = JsonDocument.Parse(body);
        if (Text(doc.RootElement, "object") != "whatsapp_business_account") return false;
        foreach (var entry in Items(doc.RootElement, "entry").Where(e => Text(e, "id") == cfg.WhatsAppWabaId))
        foreach (var change in Items(entry, "changes").Where(c => Text(c, "field") == "messages"))
        {
            var value = Field(change, "value");
            if (Text(Field(value, "metadata"), "phone_number_id") != cfg.WhatsAppGatewayUrl) continue;
            var contacts = Items(value, "contacts").ToList();
            foreach (var message in Items(value, "messages"))
            {
                var m = Parse(message, contacts, scope);
                if (m == null) continue;
                // Reintentos, incluso concurrentes, se deduplican en la base por cuenta y wamid.
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "WhatsAppEntries" ("Id","Scope","MessageId","Contact","Phone","Username","DisplayName","BodyProtected","AtUtc","Outbound","Status")
                    VALUES ({m.Id},{m.Scope},{m.MessageId},{m.Contact},{m.Phone},{m.Username},{m.DisplayName},{m.BodyProtected},{m.AtUtc},{false},{"received"})
                    ON CONFLICT ("Scope","MessageId") DO NOTHING
                    """, ct);
            }
            foreach (var status in Items(value, "statuses"))
            {
                var id = Text(status, "id");
                var phone = WhatsAppRecipient.Phone(Text(status, "recipient_id"), false);
                var uid = Text(status, "recipient_user_id");
                var parent = Text(status, "recipient_parent_user_id");
                var next = Text(status, "status");
                string[] allowed = next switch
                {
                    "sent" => ["accepted"],
                    "failed" or "delivered" => ["accepted", "sent"],
                    "read" => ["accepted", "sent", "delivered"],
                    _ => []
                };
                if (allowed.Length == 0 || id.Length == 0) continue;
                await Messages(scope).Where(x => x.Outbound && x.MessageId == id && allowed.Contains(x.Status)
                    && (x.Contact == uid || x.Contact == parent || x.Contact == phone))
                    .ExecuteUpdateAsync(update => update.SetProperty(x => x.Status, next), ct);
            }
        }
        return true;
    }

    private static JsonElement Field(JsonElement obj, string key)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var item) ? item : default;

    private static string Text(JsonElement obj, string key)
        => Field(obj, key) is { ValueKind: JsonValueKind.String } v ? v.GetString() ?? "" : "";

    private static IEnumerable<JsonElement> Items(JsonElement obj, string key)
        => Field(obj, key) is { ValueKind: JsonValueKind.Array } v ? v.EnumerateArray() : [];

    private WhatsAppEntry? Parse(JsonElement message, List<JsonElement> contacts, string scope)
    {
        var id = Text(message, "id");
        var type = Text(message, "type");
        if (id.Length is 0 or > 500 || type is "system" or "reaction" or "" ||
            !long.TryParse(Text(message, "timestamp"), out var seconds) || seconds < 1 ||
            seconds > DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60) return null;

        var uid = Text(message, "from_user_id");
        if (!WhatsAppRecipient.IsId(uid)) uid = Text(message, "from_parent_user_id");
        if (!WhatsAppRecipient.IsId(uid)) uid = "";
        var phone = WhatsAppRecipient.Phone(Text(message, "from"), false);
        if (uid == "" && phone == "") return null;
        var contact = contacts.FirstOrDefault(c => uid != ""
            ? Text(c, "user_id") == uid || Text(c, "parent_user_id") == uid
            : WhatsAppRecipient.Phone(Text(c, "wa_id"), false) == phone);
        if (uid == "" && WhatsAppRecipient.IsId(Text(contact, "user_id"))) uid = Text(contact, "user_id");
        var profile = Field(contact, "profile");
        var body = type switch
        {
            "text" => Text(Field(message, type), "body"),
            "button" => Text(Field(message, type), "text"),
            "interactive" => Text(Field(Field(message, type), Text(Field(message, type), "type")), "title"),
            "image" or "video" or "document" => Text(Field(message, type), "caption"),
            _ => ""
        };
        if (type != "text") body = $"[{type}] {body}".Trim();
        if (string.IsNullOrWhiteSpace(body)) return null;
        return new WhatsAppEntry
        {
            Scope = scope, MessageId = id, Contact = uid != "" ? uid : phone, Phone = phone,
            Username = Text(profile, "username").Trim().TrimStart('@').Replace("\0", ""),
            DisplayName = Text(profile, "name").Trim().Replace("\0", ""),
            AtUtc = DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime, BodyProtected = protector.Protect(body)
        };
    }

    public IQueryable<WhatsAppEntry> Messages(string scope) =>
        db.WhatsAppEntries.AsNoTracking().Where(m => m.Scope == scope);

    public IQueryable<WhatsAppEntry> Latest(string scope)
    {
        var latestIds = Messages(scope).Where(m => !m.Outbound).GroupBy(m => m.Contact)
            .Select(g => g.OrderByDescending(m => m.AtUtc).ThenByDescending(m => m.Id).Select(m => m.Id).First());
        return Messages(scope).Where(m => latestIds.Contains(m.Id));
    }

    public async Task ReplyToUsernameAsync(string username, string text, CancellationToken ct)
    {
        var cfg = await AccountAsync(ct) ?? throw new InvalidOperationException("Configura WhatsApp primero.");
        var scope = Scope(cfg);
        var name = username.Trim().TrimStart('@').ToLowerInvariant();
        if (name.Length == 0) throw new InvalidOperationException("Escribe el usuario completo.");
        var matches = await Latest(scope).Where(m => m.Username.ToLower() == name).Take(2).ToListAsync(ct);
        if (matches.Count != 1 || !CanReply(matches[0]))
            throw new InvalidOperationException("No hay una conversación reciente y única para ese usuario. Revisa la bandeja.");
        await ReplyAsync(scope, matches[0].Id, text, ct);
    }

    public static bool CanReply(WhatsAppEntry entry) => !entry.Outbound && entry.AtUtc > DateTime.UtcNow.AddHours(-24);

    public async Task ReplyAsync(string scope, Guid source, string text, CancellationToken ct)
    {
        var m = await Messages(scope).SingleOrDefaultAsync(x => x.Id == source && !x.Outbound, ct);
        if (m == null || !CanReply(m)) throw new InvalidOperationException("La ventana de respuesta terminó. Espera otro mensaje del contacto.");
        var destination = WhatsAppRecipient.IsId(m.Contact) ? m.Contact : WhatsAppRecipient.Phone(m.Contact, false);
        if (destination.Length == 0) throw new InvalidOperationException("Destinatario inválido.");
        var encrypted = protector.Protect(text);
        var id = await sender.SendTextAsync(destination, text, scope, ct);
        db.WhatsAppEntries.Add(new WhatsAppEntry
        {
            Scope = scope, Contact = m.Contact, Phone = m.Phone, MessageId = id, Outbound = true,
            BodyProtected = encrypted, AtUtc = DateTime.UtcNow, Status = "accepted"
        });
        await db.SaveChangesAsync(ct);
    }
}
