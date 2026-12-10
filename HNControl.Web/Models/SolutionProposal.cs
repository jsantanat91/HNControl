using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace HNControl.Web.Models;

public sealed partial class SolutionProposal
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? SurveyId { get; set; }
    public LevantamientoSurvey? Survey { get; set; }
    public Guid ClientId { get; set; }
    public Client? Client { get; set; }
    [MaxLength(40)] public string ZohoEstimateId { get; set; } = "";
    [MaxLength(32)] public string ZohoOrganizationId { get; set; } = "";
    [MaxLength(10)] public string ZohoDataCenter { get; set; } = "";
    [MaxLength(120)] public string EstimateNumber { get; set; } = "";
    [MaxLength(40)] public string ZohoStatus { get; set; } = "";
    [MaxLength(200)] public string ZohoCustomerName { get; set; } = "";
    [MaxLength(32)] public string? ZohoCustomerId { get; set; }
    public bool IsPreliminary { get; set; }
    public string? ZohoRecipientsJson { get; set; }
    public DateTime? ZohoEmailAttemptedAt { get; set; }
    public DateTime? ZohoEmailSentAt { get; set; }
    [MaxLength(64)] public string? ZohoEmailSentByUserId { get; set; }
    public byte[]? PdfBytes { get; set; }
    [MaxLength(64)] public string? PdfSha256 { get; set; }
    public DateTime? SyncedAt { get; set; }
    public DateTime? VoidedAt { get; set; }
    [MaxLength(600)] public string? VoidReason { get; set; }
    [MaxLength(64)] public string? VoidedByUserId { get; set; }
    [MaxLength(64)] public string? CreatedByUserId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    [ConcurrencyCheck] public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public Guid? ClientServiceContractId { get; set; }
    public ClientServiceContract? ClientServiceContract { get; set; }
    public Guid? ProjectId { get; set; }
    public Project? Project { get; set; }

    [NotMapped] public bool HasZohoEstimate => ZohoEstimateId.Length > 0 && ZohoEstimateId.All(char.IsAsciiDigit);
    [NotMapped] public string ZohoDraftReference => $"HN-{Id:N}";
}
