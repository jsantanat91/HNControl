using System.Security.Claims;
using HNControl.Web.Data;
using HNControl.Web.Models;

namespace HNControl.Web.Services.SecurityManagement;

public sealed class SgsiAuditWriter(ApplicationDbContext db, IHttpContextAccessor http, ILogger<SgsiAuditWriter> logger)
{
    public static readonly IReadOnlyDictionary<string, string> Labels = new Dictionary<string, string>
    {
        ["Employee.Offboard"] = "Baja y revocación de sesiones",
        ["Employee.Reactivate"] = "Reactivación de cuenta",
        ["Carrier.SecretRead"] = "Consulta de credencial de servicio",
        ["Payroll.Export"] = "Exportación de nómina",
        ["Backup.Export"] = "Exportación de respaldo",
        ["Role.Changed"] = "Cambio de rol de permisos",
        ["Employee.Permissions"] = "Asignación de permisos de empleado"
    };

    public SgsiAuditEvent Add(ClaimsPrincipal actor, string source, string action, string subjectId, bool succeeded = true)
    {
        if (!Labels.ContainsKey(action) || subjectId.Length > 80 || source.Length > 50)
            throw new ArgumentException("Tipo de evento o referencia de bitácora inválidos.");
        var entry = new SgsiAuditEvent
        {
            ActorId = actor.FindFirstValue(ClaimTypes.NameIdentifier) ?? "",
            TraceId = http.HttpContext?.TraceIdentifier ?? "",
            Source = source,
            Action = action,
            SubjectId = subjectId,
            Succeeded = succeeded
        };
        db.Set<SgsiAuditEvent>().Add(entry);
        return entry;
    }

    public void LogPersisted(SgsiAuditEvent entry) => logger.LogInformation(
        "SGSI {EventId} {At} {Source} {Action} {ActorId} {SubjectId} {Succeeded} {RequestId}",
        entry.Id, entry.At, entry.Source, entry.Action, entry.ActorId, entry.SubjectId, entry.Succeeded, entry.TraceId);

    public async Task RecordAsync(ClaimsPrincipal actor, string source, string action, string subjectId, bool succeeded, CancellationToken ct = default)
    {
        var entry = Add(actor, source, action, subjectId, succeeded);
        await db.SaveChangesAsync(ct);
        LogPersisted(entry);
    }
}
