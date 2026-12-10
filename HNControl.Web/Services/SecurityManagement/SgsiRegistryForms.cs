using System.ComponentModel.DataAnnotations;
using HNControl.Web.Models;

namespace HNControl.Web.Services.SecurityManagement;

public sealed class SgsiScopeForm
{
    public int Revision { get; set; }
    [Required, StringLength(160)] public string Title { get; set; } = "";
    [Required, StringLength(3500)] public string Boundaries { get; set; } = "";
    [StringLength(2400)] public string? Interfaces { get; set; }
    [StringLength(2400)] public string? Exclusions { get; set; }
    [StringLength(2600)] public string? RiskCriteria { get; set; }
    public DateOnly? ReviewOn { get; set; }

    public static SgsiScopeForm From(SgsiScope row) => new()
    {
        Revision = row.Revision, Title = row.Title, Boundaries = row.Boundaries, Interfaces = row.Interfaces,
        Exclusions = row.Exclusions, RiskCriteria = row.RiskCriteria, ReviewOn = row.ReviewOn
    };
}

public sealed class SgsiInventoryForm
{
    public Guid? Id { get; set; }
    public int Revision { get; set; }
    public SgsiInventoryKind Kind { get; set; } = SgsiInventoryKind.Activo;
    [Required, StringLength(180)] public string Name { get; set; } = "";
    [Required, StringLength(120)] public string Category { get; set; } = "";
    [StringLength(180)] public string? LocationOrService { get; set; }
    [StringLength(1800)] public string? Notes { get; set; }
    [Required, StringLength(64)] public string OwnerUserId { get; set; } = "";
    public Guid? ProviderId { get; set; }
    public bool Active { get; set; } = true;
    public DateOnly? ReviewOn { get; set; }

    public static SgsiInventoryForm From(SgsiInventoryEntry row) => new()
    {
        Id = row.Id, Revision = row.Revision, Kind = row.Kind, Name = row.Name, Category = row.Category,
        LocationOrService = row.LocationOrService, Notes = row.Notes, OwnerUserId = row.OwnerUserId,
        ProviderId = row.ProviderId, Active = row.Active, ReviewOn = row.ReviewOn
    };
}

public sealed class SgsiRiskForm
{
    public Guid? Id { get; set; }
    public int Revision { get; set; }
    [Required, StringLength(180)] public string Title { get; set; } = "";
    [Required, StringLength(2500)] public string Scenario { get; set; } = "";
    public Guid? InventoryId { get; set; }
    [Required, StringLength(64)] public string OwnerUserId { get; set; } = "";
    [Required, Range(1, 5)] public int? Impact { get; set; }
    [Required, Range(1, 5)] public int? Likelihood { get; set; }
    public SgsiTreatment Treatment { get; set; }
    [StringLength(2600)] public string? TreatmentPlan { get; set; }
    [Range(1, 5)] public int? ResidualImpact { get; set; }
    [Range(1, 5)] public int? ResidualLikelihood { get; set; }
    public DateOnly? ReviewOn { get; set; }

    public static SgsiRiskForm From(SgsiRisk row) => new()
    {
        Id = row.Id, Revision = row.Revision, Title = row.Title, Scenario = row.Scenario,
        InventoryId = row.InventoryId, OwnerUserId = row.OwnerUserId, Impact = row.Impact, Likelihood = row.Likelihood,
        Treatment = row.Treatment, TreatmentPlan = row.TreatmentPlan, ResidualImpact = row.ResidualImpact,
        ResidualLikelihood = row.ResidualLikelihood, ReviewOn = row.ReviewOn
    };
}

public sealed class SgsiControlForm
{
    public Guid? Id { get; set; }
    public int Revision { get; set; }
    [Required, StringLength(80)] public string Code { get; set; } = "";
    [Required, StringLength(180)] public string Name { get; set; } = "";
    [StringLength(2200)] public string? Justification { get; set; }
    public SgsiApplicability Applicability { get; set; }
    public SgsiImplementation Implementation { get; set; }
    [StringLength(64)] public string? OwnerUserId { get; set; }
    [StringLength(2400)] public string? ImplementationNotes { get; set; }

    public static SgsiControlForm From(SgsiControl row) => new()
    {
        Id = row.Id, Revision = row.Revision, Code = row.Code, Name = row.Name, Justification = row.Justification,
        Applicability = row.Applicability, Implementation = row.Implementation, OwnerUserId = row.OwnerUserId,
        ImplementationNotes = row.ImplementationNotes
    };
}
