using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Models;

public enum SgsiInventoryKind { Activo = 1, Proveedor }
public enum SgsiTreatment
{
    [Display(Name = "Por definir")] Pending,
    [Display(Name = "Reducir")] Reduce,
    [Display(Name = "Evitar")] Avoid,
    [Display(Name = "Compartir")] Share,
    [Display(Name = "Retener")] Retain
}
public enum SgsiApplicability
{
    [Display(Name = "Por evaluar")] Pending,
    [Display(Name = "Aplica")] Applies,
    [Display(Name = "No aplica")] Excluded
}
public enum SgsiImplementation
{
    [Display(Name = "Por iniciar")] Pending,
    [Display(Name = "En curso")] InProgress,
    [Display(Name = "Implantado")] Implemented
}
public enum SgsiVerification
{
    [Display(Name = "Sin verificar")] Pending,
    [Display(Name = "Conforme")] Passed,
    [Display(Name = "Con observaciones")] Findings
}

public interface ISgsiRevisioned
{
    Guid Id { get; }
    int Revision { get; }
}

[Table("SgsiScopes")]
public sealed class SgsiScope : ISgsiRevisioned
{
    public static readonly Guid RegistryId = new("73cb6168-e4ec-4c5b-ac8c-8e823dfc73ae");
    public Guid Id { get; set; } = RegistryId;
    [ConcurrencyCheck] public int Revision { get; set; }
    [MaxLength(160)] public string Title { get; set; } = "";
    [MaxLength(3500)] public string Boundaries { get; set; } = "";
    [MaxLength(2400)] public string Interfaces { get; set; } = "";
    [MaxLength(2400)] public string Exclusions { get; set; } = "";
    [MaxLength(2600)] public string RiskCriteria { get; set; } = "";
    public DateOnly? ReviewOn { get; set; }
    public DateTime UpdatedAt { get; set; }
}

[Table("SgsiInventoryEntries")]
public sealed class SgsiInventoryEntry : ISgsiRevisioned
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [ConcurrencyCheck] public int Revision { get; set; }
    public SgsiInventoryKind Kind { get; set; }
    [MaxLength(180)] public string Name { get; set; } = "";
    [MaxLength(120)] public string Category { get; set; } = "";
    [MaxLength(180)] public string LocationOrService { get; set; } = "";
    [MaxLength(1800)] public string Notes { get; set; } = "";
    [MaxLength(64)] public string OwnerUserId { get; set; } = "";
    public Guid? ProviderId { get; set; }
    public bool Active { get; set; } = true;
    public DateOnly? ReviewOn { get; set; }
    public DateTime UpdatedAt { get; set; }
}

[Table("SgsiRisks")]
public sealed class SgsiRisk : ISgsiRevisioned
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [ConcurrencyCheck] public int Revision { get; set; }
    [MaxLength(180)] public string Title { get; set; } = "";
    [MaxLength(2500)] public string Scenario { get; set; } = "";
    public Guid? InventoryId { get; set; }
    [MaxLength(64)] public string OwnerUserId { get; set; } = "";
    public int Impact { get; set; }
    public int Likelihood { get; set; }
    public SgsiTreatment Treatment { get; set; }
    [MaxLength(2600)] public string TreatmentPlan { get; set; } = "";
    public int? ResidualImpact { get; set; }
    public int? ResidualLikelihood { get; set; }
    public DateOnly? ReviewOn { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? LastAcceptedAt { get; set; }
    [NotMapped] public int InherentScore => Impact * Likelihood;
    [NotMapped] public int? ResidualScore => ResidualImpact * ResidualLikelihood;
}

[Table("SgsiRiskAcceptances")]
[PrimaryKey(nameof(RiskId), nameof(RiskRevision))]
public sealed class SgsiRiskAcceptance
{
    public Guid RiskId { get; set; }
    public int RiskRevision { get; set; }
    [MaxLength(64)] public string AcceptedByUserId { get; set; } = "";
    [MaxLength(256)] public string AcceptedByName { get; set; } = "";
    public DateTime AcceptedAt { get; set; }
    [MaxLength(2000)] public string Justification { get; set; } = "";
    public string SnapshotJson { get; set; } = "";
}

[Table("SgsiControls")]
public sealed class SgsiControl : ISgsiRevisioned
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [ConcurrencyCheck] public int Revision { get; set; }
    [MaxLength(80)] public string Code { get; set; } = "";
    [MaxLength(180)] public string Name { get; set; } = "";
    [MaxLength(2200)] public string Justification { get; set; } = "";
    public SgsiApplicability Applicability { get; set; }
    public SgsiImplementation Implementation { get; set; }
    [MaxLength(64)] public string OwnerUserId { get; set; } = "";
    [MaxLength(2400)] public string ImplementationNotes { get; set; } = "";
    public SgsiVerification Verification { get; set; }
    [MaxLength(2000)] public string VerificationNotes { get; set; } = "";
    [MaxLength(64)] public string VerifiedByUserId { get; set; } = "";
    [MaxLength(256)] public string VerifiedByName { get; set; } = "";
    public DateTime? VerifiedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

[Table("SgsiRiskControls")]
[PrimaryKey(nameof(RiskId), nameof(ControlId))]
public sealed class SgsiRiskControl
{
    public Guid RiskId { get; set; }
    public Guid ControlId { get; set; }
}

[Table("SgsiControlEvidence")]
[PrimaryKey(nameof(ControlId), nameof(RevisionId))]
public sealed class SgsiControlEvidence
{
    public Guid ControlId { get; set; }
    public Guid RevisionId { get; set; }
    [MaxLength(400)] public string Purpose { get; set; } = "";
    public DateTime LinkedAt { get; set; }
}

[Table("SgsiRegistryEvents")]
[Index(nameof(EntityType), nameof(EntityId), nameof(CreatedAt))]
public sealed class SgsiRegistryEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [MaxLength(24)] public string EntityType { get; set; } = "";
    public Guid EntityId { get; set; }
    [MaxLength(40)] public string Action { get; set; } = "";
    [MaxLength(64)] public string ActorUserId { get; set; } = "";
    [MaxLength(256)] public string ActorName { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public string SnapshotJson { get; set; } = "";
}

public static class SgsiRegistrySchema
{
    public static void Configure(ModelBuilder model)
    {
        model.Entity<SgsiScope>();
        model.Entity<SgsiInventoryEntry>().HasOne<SgsiInventoryEntry>().WithMany().HasForeignKey(x => x.ProviderId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<SgsiRisk>().HasOne<SgsiInventoryEntry>().WithMany().HasForeignKey(x => x.InventoryId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<SgsiRiskAcceptance>().HasOne<SgsiRisk>().WithMany().HasForeignKey(x => x.RiskId).OnDelete(DeleteBehavior.Restrict);
        model.Entity<SgsiControl>().HasIndex(x => x.Code).IsUnique();
        model.Entity<SgsiRiskControl>(links =>
        {
            links.HasOne<SgsiRisk>().WithMany().HasForeignKey(x => x.RiskId).OnDelete(DeleteBehavior.Restrict);
            links.HasOne<SgsiControl>().WithMany().HasForeignKey(x => x.ControlId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<SgsiControlEvidence>(links =>
        {
            links.HasOne<SgsiControl>().WithMany().HasForeignKey(x => x.ControlId).OnDelete(DeleteBehavior.Restrict);
            links.HasOne<InternalDocumentRevision>().WithMany().HasForeignKey(x => x.RevisionId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<SgsiRegistryEvent>();
    }
}
