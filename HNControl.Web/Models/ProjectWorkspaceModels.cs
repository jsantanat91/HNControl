using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;

namespace HNControl.Web.Models;

[Table("ProjectWorkspaces")]
public sealed class ProjectWorkspace
{
    [Key] public Guid ProjectId { get; set; }
    public Project? Project { get; set; }
    [ConcurrencyCheck] public int Revision { get; set; }
    [MaxLength(6400)] public string Charter { get; set; } = "";
    [MaxLength(2000)] public string SuccessCriteria { get; set; } = "";
    public string StakeholdersJson { get; set; } = "[]";
    public string MilestonesJson { get; set; } = "[]";
    public long? OpenProjectId { get; set; }
    public long? NextcloudFolderId { get; set; }
    public string GoLiveJson { get; set; } = "{}";
    public DateTime? GoLiveAt { get; set; }
    [MaxLength(256)] public string GoLiveBy { get; set; } = "";
    public DateTime UpdatedAt { get; set; }

    public List<ProjectStakeholder> GetStakeholders() =>
        JsonSerializer.Deserialize<List<ProjectStakeholder>>(StakeholdersJson) ?? [];

    public List<ProjectMilestone> GetMilestones() =>
        JsonSerializer.Deserialize<List<ProjectMilestone>>(MilestonesJson) ?? [];

    public ProjectGoLive GetGoLive() =>
        JsonSerializer.Deserialize<ProjectGoLive>(GoLiveJson) ?? new();
}

[Table("ProjectWorkspaceEvents")]
[Microsoft.EntityFrameworkCore.Index(nameof(ProjectId), nameof(CreatedAt))]
public sealed class ProjectWorkspaceEvent
{
    [Key] public Guid Id { get; set; }
    public Guid ProjectId { get; set; }
    public Project? Project { get; set; }
    [MaxLength(256)] public string Actor { get; set; } = "";
    [MaxLength(240)] public string Action { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

public sealed record ProjectStakeholder(Guid Id, string Name, string Role, string Email, Guid? ClientContactId = null)
{
    public static bool IsValidEmail(string? email)
    {
        email = email?.Trim();
        return email is { Length: > 0 and <= 256 }
            && !email.Any(char.IsWhiteSpace)
            && System.Net.Mail.MailAddress.TryCreate(email, out var parsed)
            && string.Equals(parsed.Address, email, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record ProjectMilestone(Guid Id, string Title, string Owner, DateOnly Start, DateOnly End, bool Done);

public sealed class ProjectGoLive
{
    public Guid? OrderId { get; set; }
    [StringLength(400)] public string? ExternalOrderEvidence { get; set; }
    public bool OrderSent { get; set; }
    public bool WelcomeSent { get; set; }
    public bool BillingReady { get; set; }
    public bool InventoryReady { get; set; }
    public bool SupportReady { get; set; }
    [StringLength(2000)] public string? Evidence { get; set; }

    public bool HasAllManualChecks() =>
        OrderSent && WelcomeSent && BillingReady && InventoryReady && SupportReady;

    public bool CanComplete(bool linkedSignedOrder)
    {
        var hasOrderEvidence = OrderId.HasValue
            ? linkedSignedOrder
            : !string.IsNullOrWhiteSpace(ExternalOrderEvidence);

        return hasOrderEvidence && HasAllManualChecks() && !string.IsNullOrWhiteSpace(Evidence);
    }
}
