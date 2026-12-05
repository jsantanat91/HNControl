using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Models;

[PrimaryKey(nameof(Organization), nameof(DataCenter), nameof(InvoiceId), nameof(Action))]
public sealed class ZohoInvoiceAction
{
    [MaxLength(32)] public string Organization { get; set; } = "";
    [MaxLength(10)] public string DataCenter { get; set; } = "";
    [MaxLength(32)] public string InvoiceId { get; set; } = "";
    [MaxLength(8)] public string Action { get; set; } = "";
    [MaxLength(450)] public string RequestedBy { get; set; } = "";
    public DateTimeOffset RequestedAt { get; set; }
    public DateTimeOffset? AcceptedAt { get; set; }
}
