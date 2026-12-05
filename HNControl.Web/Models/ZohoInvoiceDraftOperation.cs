using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace HNControl.Web.Models;

[Table("ZohoInvoiceDraftOperations")]
public sealed class ZohoInvoiceDraftOperation
{
    public const string Submitted = "submitted";
    public const string Confirmed = "confirmed";
    public const string Rejected = "rejected";

    public Guid Id { get; set; }
    public Guid ClientId { get; set; }
    public Guid? ProposalId { get; set; }
    [MaxLength(64)] public string? CreatedByUserId { get; set; }
    [MaxLength(32)] public string OrganizationId { get; set; } = "";
    [MaxLength(10)] public string DataCenter { get; set; } = "";
    [MaxLength(32)] public string CustomerId { get; set; } = "";
    [MaxLength(40)] public string? EstimateId { get; set; }
    [MaxLength(64)] public string DraftKey { get; set; } = "";
    public decimal? EstimateTotal { get; set; }
    [MaxLength(10)] public string? EstimateCurrency { get; set; }
    [MaxLength(40)] public string? InvoiceId { get; set; }
    [MaxLength(100)] public string? InvoiceNumber { get; set; }
    [MaxLength(15)] public string Status { get; set; } = Submitted;
    [MaxLength(600)] public string? Error { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    [ConcurrencyCheck] public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    [NotMapped] public string Reference => $"HN-F-{Id:N}";
}
