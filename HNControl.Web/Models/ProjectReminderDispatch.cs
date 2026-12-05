using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Models;

[Table("ProjectReminderDispatches")]
[PrimaryKey(nameof(Kind), nameof(SubjectId), nameof(Phase))]
public sealed class ProjectReminderDispatch
{
    [MaxLength(16)] public string Kind { get; set; } = "";
    public Guid SubjectId { get; set; }
    [MaxLength(24)] public string Phase { get; set; } = "";
    public Guid ProjectId { get; set; }
    public Project? Project { get; set; }
    public DateTime AttemptedAt { get; set; }
    public DateTime? SentAt { get; set; }
}
