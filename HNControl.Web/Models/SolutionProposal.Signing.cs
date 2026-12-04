using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace HNControl.Web.Models;

public sealed partial class SolutionProposal
{
    public string? NotificationContactsJson { get; set; }
    public DateTime? SigningIssuedAt { get; set; }
    [MaxLength(64)] public string? SigningToken { get; set; }
    public DateTime? SigningTokenExpiresAt { get; set; }
    public DateTime? SigningEmailSentAt { get; set; }

    public DateTime? ClientSignedAt { get; set; }
    [MaxLength(500)] public string? ClientSignaturePath { get; set; }
    public DateTime? ProviderSignedAt { get; set; }
    [MaxLength(200)] public string? ProviderSignedByName { get; set; }
    [MaxLength(256)] public string? ProviderSignedByEmail { get; set; }
    [MaxLength(64)] public string? ProviderSignedByUserId { get; set; }
    [MaxLength(500)] public string? ProviderSignaturePath { get; set; }
    [MaxLength(500)] public string? SignedPdfPath { get; set; }
    [MaxLength(64)] public string? SignedPdfSha256 { get; set; }
    public DateTime? SigningConfirmationSentAt { get; set; }

    [NotMapped]
    public bool IsFullySigned => ClientSignedAt.HasValue && ProviderSignedAt.HasValue
        && !string.IsNullOrWhiteSpace(SignedPdfPath);
}
