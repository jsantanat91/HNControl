using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace HNControl.Web.Models;

[Table("ProjectPlanExecutions")]
public sealed class ProjectPlanExecution
{
    [Key] public Guid Id { get; set; }
    public Guid ProjectId { get; set; }
    public long OpenProjectId { get; set; }
    public long WorkPackageId { get; set; }
    public int Revision { get; set; }
    [MaxLength(255)] public string ActivityTitle { get; set; } = "";
    public DateOnly? ActualStart { get; set; }
    public DateOnly? ActualFinish { get; set; }
    public DateTime RecordedAt { get; set; }
    [MaxLength(64)] public string ActorUserId { get; set; } = "";
    [MaxLength(256)] public string Actor { get; set; } = "";
    [MaxLength(400)] public string Note { get; set; } = "";
}
