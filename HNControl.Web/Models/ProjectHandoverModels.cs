using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace HNControl.Web.Models;

[Table("ProjectHandovers")]
public sealed class ProjectHandover
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ProjectId { get; set; }
    public Project? Project { get; set; }
    [MaxLength(12)] public string Kind { get; set; } = "entrega";
    public int Number { get; set; }
    public string SnapshotJson { get; set; } = "";
    [MaxLength(64)] public string ScopeSha256 { get; set; } = "";
    public byte[] OriginalPdf { get; set; } = [];
    [MaxLength(64)] public string OriginalPdfSha256 { get; set; } = "";
    public byte[]? FinalPdf { get; set; }
    [MaxLength(64)] public string? FinalPdfSha256 { get; set; }
    public DateTime IssuedAt { get; set; }
    [MaxLength(64)] public string IssuedByUserId { get; set; } = "";
    public DateTime? CompletedAt { get; set; }
    public DateTime? SupersededAt { get; set; }
    public List<ProjectHandoverSigner> Signers { get; set; } = [];
}

[Table("ProjectHandoverSigners")]
public sealed class ProjectHandoverSigner
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid HandoverId { get; set; }
    public ProjectHandover? Handover { get; set; }
    public Guid? StakeholderId { get; set; }
    [MaxLength(180)] public string Name { get; set; } = "";
    [MaxLength(120)] public string Role { get; set; } = "";
    [MaxLength(256)] public string Email { get; set; } = "";
    public bool RepresentsProvider { get; set; }
    [MaxLength(64)] public string? TokenSha256 { get; set; }
    public DateTime? TokenExpiresAt { get; set; }
    public DateTime? InvitationAttemptedAt { get; set; }
    public DateTime? InvitationSentAt { get; set; }
    public int InvitationCount { get; set; }
    public DateTime? SignedAt { get; set; }
    public byte[]? SignaturePng { get; set; }
    [MaxLength(64)] public string? SignatureSha256 { get; set; }
    public DateTime? ConfirmationSentAt { get; set; }
}
