using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace HNControl.Web.Controllers;

[AllowAnonymous, Route("api/whatsapp/webhook")]
public sealed class WhatsAppWebhookController(WhatsAppInbox inbox) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Verify(CancellationToken ct)
    {
        var cfg = await inbox.AccountAsync(ct);
        var token = cfg?.WhatsAppWebhookVerifyToken;
        var challenge = Request.Query["hub.challenge"].ToString();
        if (cfg?.WhatsAppEnabled != true || string.IsNullOrWhiteSpace(token) ||
            Request.Query["hub.mode"] != "subscribe" || string.IsNullOrWhiteSpace(challenge) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token),
                Encoding.UTF8.GetBytes(Request.Query["hub.verify_token"].ToString()))) return Unauthorized();
        return Content(challenge, "text/plain");
    }

    [HttpPost, RequestSizeLimit(3 * 1024 * 1024)]
    public async Task<IActionResult> Receive(CancellationToken ct)
    {
        var signature = Request.Headers["X-Hub-Signature-256"].ToString();
        if (signature.Length != 71) return Unauthorized();
        var cfg = await inbox.AccountAsync(ct);
        if (cfg == null) return Unauthorized();
        using var buffer = new MemoryStream();
        await Request.Body.CopyToAsync(buffer, ct);
        try
        {
            return await inbox.AcceptAsync(cfg, buffer.ToArray(), signature, ct) ? Ok() : Unauthorized();
        }
        catch (JsonException) { return BadRequest(); }
    }
}
