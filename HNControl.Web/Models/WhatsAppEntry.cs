using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Models;

public class WhatsAppWebhookKey
{
    [Key] public string Scope { get; set; } = "";
    public string SecretProtected { get; set; } = "";
}

[Index(nameof(Scope), nameof(MessageId), IsUnique = true)]
[Index(nameof(Scope), nameof(Contact), nameof(AtUtc))]
public class WhatsAppEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Scope { get; set; } = "";
    public string MessageId { get; set; } = "";
    public string Contact { get; set; } = "";
    public string Phone { get; set; } = "";
    public string Username { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string BodyProtected { get; set; } = "";
    public DateTime AtUtc { get; set; }
    public bool Outbound { get; set; }
    public string Status { get; set; } = "";
}
