using System.ComponentModel.DataAnnotations;

namespace HNControl.Web.Models;

public sealed class ZohoRecurringInvoiceOperation
{
    [Key, MaxLength(64)] public string RequestKey { get; set; } = "";
    [MaxLength(32)] public string OrganizationId { get; set; } = "";
    [MaxLength(12)] public string DataCenter { get; set; } = "";
    [MaxLength(32)] public string CustomerId { get; set; } = "";
    [MaxLength(32)] public string? SourceInvoiceId { get; set; }
    [MaxLength(32)] public string? RecurringInvoiceId { get; set; }
    [MaxLength(100)] public string ProfileName { get; set; } = "";
    [MaxLength(450)] public string? CreatedByUserId { get; set; }
    public Guid ClientId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}
