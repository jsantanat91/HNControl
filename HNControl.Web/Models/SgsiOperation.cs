using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace HNControl.Web.Models;

public enum SgsiOperationKind { Incident = 1, ProductionChange, Continuity, AccessReview, InternalAudit, ManagementReview, CorrectiveAction }
public enum SgsiOperationStatus { Open = 1, InReview, Approved, Closed }
public enum SgsiOperationOutcome { Completed = 1, WithFindings, Reverted, Cancelled, Failed }
public enum SgsiAccessReviewMode { Periodic = 1, Offboarding }
public enum SgsiAccessCheck { Reviewed = 1, Revoked, NotApplicable }

public sealed class SgsiOperation
{
    public Guid Id { get; set; }
    public SgsiOperationKind Kind { get; set; }
    public SgsiOperationStatus Status { get; set; } = SgsiOperationStatus.Open;
    [ConcurrencyCheck] public int Revision { get; set; } = 1;
    [MaxLength(160)] public string Title { get; set; } = "";
    [MaxLength(3000)] public string Description { get; set; } = "";
    [MaxLength(64)] public string OwnerId { get; set; } = "";
    [MaxLength(200)] public string Owner { get; set; } = "";
    public DateOnly DueOn { get; set; }
    public Guid? RelatedOperationId { get; set; }
    public Guid? ClientId { get; set; }
    [MaxLength(250)] public string? ClientLabel { get; set; }
    public long? SupportTicketId { get; set; }
    [MaxLength(32)] public string? SupportFolio { get; set; }
    public Guid? EvidenceRevisionId { get; set; }
    public string DetailsJson { get; set; } = "{}";
    public SgsiOperationOutcome? Outcome { get; set; }
    [MaxLength(2000)] public string? ClosureEvidence { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public DateTime? ClosedAt { get; set; }

    public SgsiOperationDetails ReadDetails() => JsonSerializer.Deserialize<SgsiOperationDetails>(DetailsJson) ?? new();
}

public sealed class SgsiOperationDetails
{
    public DateOnly? EventOn { get; set; }
    [MaxLength(16)] public string? Severity { get; set; }
    [MaxLength(2000)] public string? Impact { get; set; }
    [MaxLength(2000)] public string? Containment { get; set; }
    [MaxLength(80)] public string? Release { get; set; }
    [MaxLength(64)] public string? Commit { get; set; }
    [MaxLength(2000)] public string? Tests { get; set; }
    [MaxLength(2000)] public string? Rollback { get; set; }
    public int? RpoTarget { get; set; }
    public int? RtoTarget { get; set; }
    public int? RpoActual { get; set; }
    public int? RtoActual { get; set; }
    [MaxLength(2000)] public string? Findings { get; set; }
    [MaxLength(2000)] public string? ActionPlan { get; set; }
    public SgsiAccessReviewMode? AccessMode { get; set; }
    [MaxLength(160)] public string? AccessSubject { get; set; }
    public SgsiAccessCheck? ControlAccess { get; set; }
    public SgsiAccessCheck? SupportAccess { get; set; }
    public SgsiAccessCheck? NextcloudAccess { get; set; }
    public SgsiAccessCheck? OpenProjectAccess { get; set; }
    public SgsiAccessCheck? TokenAccess { get; set; }
}

public sealed class SgsiOperationEvent
{
    public Guid Id { get; set; }
    public Guid OperationId { get; set; }
    public int Revision { get; set; }
    [MaxLength(24)] public string Action { get; set; } = "";
    [MaxLength(64)] public string ActorId { get; set; } = "";
    [MaxLength(200)] public string Actor { get; set; } = "";
    [MaxLength(2000)] public string? Note { get; set; }
    public DateTime OccurredAt { get; set; }
}
