using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

internal static class WhatsAppTests
{
    private sealed class Transport : HttpMessageHandler, IHttpClientFactory
    {
        public readonly List<JsonElement> Requests = [];
        public HttpClient CreateClient(string name) => new(this, false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { messages = new[] { new { id = $"wamid.out{Requests.Count}" } } }))
            };
        }
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        const string id = "MX.13491208655302741918";
        const string parent = "MX.ENT.ABC0123";
        check(WhatsAppRecipient.Parse(id) == id && WhatsAppRecipient.IsId(parent)
            && WhatsAppRecipient.IsId("US." + new string('a', 128)), "WA acepta BSUID y BSUID de cartera matriz.");
        check(WhatsAppRecipient.Alerts($"55 1234 5678, {id};+5215512345678 {parent}").SequenceEqual(["525512345678", id, parent]),
            "WA conserva teléfonos mexicanos, elimina duplicados y respeta los identificadores.");
        check(!WhatsAppRecipient.IsId("MX." + new string('a', 129)) && !WhatsAppRecipient.IsId("mx.abc")
            && WhatsAppRecipient.Phone(id) == "", "WA no confunde un identificador con un teléfono.");
        check(WhatsAppRecipient.Parse(WhatsAppRecipient.PhoneOnly("+3312345678")) == "3312345678", "WA conserva prefijos internacionales explícitos.");
        await using var sql = new SqliteConnection("Data Source=:memory:");
        await sql.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(sql).Options);
        await db.Database.EnsureCreatedAsync();
        var protector = new SecretProtector(new EphemeralDataProtectionProvider());
        var cfg = new SystemConfiguration { WhatsAppEnabled = true, WhatsAppWabaId = "999", WhatsAppGatewayUrl = "111",
            WhatsAppApiKeyProtected = protector.Protect("test") };
        var scope = WhatsAppInbox.Scope(cfg);
        db.SystemConfigurations.Add(cfg);
        db.WhatsAppWebhookKeys.Add(new WhatsAppWebhookKey { Scope = scope, SecretProtected = protector.Protect("fixture") });
        await db.SaveChangesAsync();
        var transport = new Transport();
        var sender = new MetaWhatsAppSender(db, protector, transport, NullLogger<MetaWhatsAppSender>.Instance);
        var inbox = new WhatsAppInbox(db, protector, sender);

        async Task<bool> Hook(object[] messages, object[] statuses, string number = "111", bool tamper = false)
        {
            var value = new { metadata = new { phone_number_id = number }, messages, statuses, contacts = new[]
            {
                new { user_id = "US.wrong", profile = new { username = "other", name = "Other" } },
                new { user_id = id, profile = new { username = "ana.test", name = "Ana" } }
            } };
            var body = JsonSerializer.SerializeToUtf8Bytes(new { @object = "whatsapp_business_account",
                entry = new[] { new { id = "999", changes = new[] { new { field = "messages", value } } } } });
            var signature = "sha256=" + Convert.ToHexString(HMACSHA256.HashData("fixture"u8, body));
            if (tamper) body[5] ^= 1;
            return await inbox.AcceptAsync(cfg, body, signature, default);
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        object[] incoming = [new { from_user_id = id, id = "wamid.in", type = "text", text = new { body = "hola" }, timestamp = now.ToString() }];
        check(!await Hook(incoming, [], tamper:true) && !await db.WhatsAppEntries.AnyAsync(), "WA rechaza un webhook alterado.");
        await Hook(incoming, [], "112");
        check(!await db.WhatsAppEntries.AnyAsync(), "WA ignora otra línea de la misma cuenta.");
        await Hook(incoming, []);
        await Hook(incoming, []);
        var first = await inbox.Messages(scope).SingleAsync();
        check(first.Contact == id && first.Phone == "" && first.Username == "ana.test" && first.DisplayName == "Ana"
            && first.BodyProtected != "hola" && protector.Unprotect(first.BodyProtected) == "hola", "WA guarda una sola copia cifrada sin número y enlaza el perfil correcto.");
        await inbox.ReplyToUsernameAsync("@Ana.Test", "Buenas tardes", default);
        var reply = transport.Requests.Single();
        check(reply.GetProperty("recipient").GetString() == id && !reply.TryGetProperty("to", out _), "WA responde sin teléfono con recipient.");
        await Hook([], [new { id = "wamid.out1", status = "read", recipient_user_id = "US.wrong" }]);
        check((await inbox.Messages(scope).SingleAsync(m => m.Outbound)).Status == "accepted", "WA impide cambios de estado de otro contacto.");
        await Hook([], [new { id = "wamid.out1", status = "read", recipient_user_id = id }, new { id = "wamid.out1", status = "sent", recipient_user_id = id }]);
        check((await inbox.Messages(scope).SingleAsync(m => m.Outbound)).Status == "read", "WA conserva el estado de lectura ante eventos desordenados.");
        await Hook([new { from_user_id = id, from = "525512345678", id = "wamid.in2", type = "text", text = new { body = "otro" }, timestamp = (now+1).ToString() }], []);
        check((await inbox.Latest(scope).Where(m => m.Username.ToLower().Contains("ana")).SingleAsync()).Phone == "525512345678",
            "WA muestra el último contacto al compartir número sin dividir la conversación.");
        await Hook([new { from = "525555551234", id = "wamid.old", type = "text", text = new { body = "antiguo" }, timestamp = (now-86410).ToString() }], []);
        var old = await inbox.Messages(scope).SingleAsync(x => x.MessageId == "wamid.old");
        async Task Reject(Func<Task> action, string label)
        {
            var before = transport.Requests.Count;
            try { await action(); }
            catch (InvalidOperationException) { check(before == transport.Requests.Count, label); return; }
            throw new Exception(label);
        }
        await Reject(() => inbox.ReplyToUsernameAsync("@desconocido", "error", default), "WA rechaza alias sin conversación.");
        db.WhatsAppEntries.Add(new WhatsAppEntry { Scope = scope, MessageId = "wamid.duplicate", Contact = "US.another", Username = "ana.test", AtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        await Reject(() => inbox.ReplyToUsernameAsync("@ana.test", "error", default), "WA rechaza alias ambiguos entre identificadores.");
        await Reject(() => inbox.ReplyAsync(scope, old.Id, "error", default), "WA bloquea respuestas después de 24 horas.");
        await Reject(() => inbox.ReplyAsync("other", first.Id, "error", default), "WA aísla conversaciones por cuenta.");
        await Reject(() => sender.SendAsync("@ana5512345678", "error"), "WA no extrae dígitos de un alias.");
        await Reject(() => sender.SendTemplateAsync(new(id,"otp",["1234"],AuthenticationCode:true)), "WA exige teléfono para autenticación.");
        await sender.SendTemplateAsync(new(parent, "ticket", ["aviso"]));
        check(transport.Requests.Last().GetProperty("recipient").GetString() == parent && !transport.Requests.Last().TryGetProperty("to", out _),
            "WA envía las plantillas de utilidad al identificador correcto.");
        await sender.SendAsync("+5215512345678", "prueba");
        check(transport.Requests.Last().GetProperty("to").GetString() == "525512345678" && !transport.Requests.Last().TryGetProperty("recipient", out _),
            "WA conserva el envío por número.");
    }
}
