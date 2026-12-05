using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;

namespace HNControl.Web.Models;

[Table("ProjectPlanBaselines")]
public sealed class ProjectPlanBaseline
{
    [Key] public Guid Id { get; set; }
    public Guid ProjectId { get; set; }
    public long OpenProjectId { get; set; }
    public int Revision { get; set; }
    public DateTime CapturedAt { get; set; }
    [MaxLength(64)] public string ActorUserId { get; set; } = "";
    [MaxLength(256)] public string Actor { get; set; } = "";
    [MaxLength(400)] public string Reason { get; set; } = "";
    public string ActivitiesJson { get; set; } = "[]";

    public IReadOnlyList<ProjectBaselineActivity> ReadActivities() =>
        JsonSerializer.Deserialize<List<ProjectBaselineActivity>>(ActivitiesJson) ?? [];
}

public sealed record ProjectBaselineActivity(long Id, string Subject, DateOnly? Start, DateOnly? Due);
