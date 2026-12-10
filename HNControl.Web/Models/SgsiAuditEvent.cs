using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Models;

public sealed class SgsiAuditEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
    [MaxLength(64)] public string ActorId { get; set; } = "";
    [MaxLength(50)] public string Source { get; set; } = "";
    [MaxLength(70)] public string Action { get; set; } = "";
    [MaxLength(80)] public string SubjectId { get; set; } = "";
    [MaxLength(100)] public string TraceId { get; set; } = "";
    public bool Succeeded { get; set; }

    public static void Configure(ModelBuilder model) => model.Entity<SgsiAuditEvent>(entity =>
    {
        entity.ToTable("SgsiAuditEvents");
        entity.HasIndex(x => new { x.At, x.Id });
        entity.HasIndex(x => new { x.Action, x.SubjectId, x.At });
    });
}
