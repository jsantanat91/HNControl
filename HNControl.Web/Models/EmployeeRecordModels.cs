using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Models;

public enum EmployeeRecordDocumentKind { Ine = 1, ProofOfAddress, TaxCertificate, SocialSecurity, Curp, EmploymentContract, Other }
public enum EmployeeRecordDocumentStatus { Uploaded = 1, Verified, Replaced, Revoked }
public enum EmployeeRecordEventKind { Uploaded = 1, Replaced, Verified, Revoked, Viewed, Downloaded }

public static class EmployeeRecordCatalog
{
    public static string Name(EmployeeRecordDocumentKind kind) => kind switch
    {
        EmployeeRecordDocumentKind.Ine => "Identificación oficial (INE)",
        EmployeeRecordDocumentKind.ProofOfAddress => "Comprobante de domicilio",
        EmployeeRecordDocumentKind.TaxCertificate => "Constancia de situación fiscal (RFC)",
        EmployeeRecordDocumentKind.SocialSecurity => "Comprobante del número de seguridad social (NSS)",
        EmployeeRecordDocumentKind.Curp => "Constancia de CURP",
        EmployeeRecordDocumentKind.EmploymentContract => "Contrato laboral firmado",
        EmployeeRecordDocumentKind.Other => "Otro documento",
        _ => ""
    };

    public static string Name(EmployeeRecordEventKind action) => action switch
    {
        EmployeeRecordEventKind.Uploaded => "Archivo cargado",
        EmployeeRecordEventKind.Replaced => "Versión reemplazada",
        EmployeeRecordEventKind.Verified => "Versión verificada",
        EmployeeRecordEventKind.Revoked => "Versión revocada",
        EmployeeRecordEventKind.Viewed => "Archivo abierto",
        EmployeeRecordEventKind.Downloaded => "Archivo descargado",
        _ => ""
    };

    public static bool Required(EmployeeRecordDocumentKind kind) => kind is EmployeeRecordDocumentKind.Ine
        or EmployeeRecordDocumentKind.ProofOfAddress or EmployeeRecordDocumentKind.TaxCertificate or EmployeeRecordDocumentKind.SocialSecurity;
}

[Table("EmployeeRecordDocuments")]
public sealed class EmployeeRecordDocument
{
    public Guid Id { get; set; }
    [MaxLength(64)] public string EmployeeUserId { get; set; } = "";
    public EmployeeRecordDocumentKind Kind { get; set; }
    public int Version { get; set; }
    [ConcurrencyCheck] public int WorkflowVersion { get; set; } = 1;
    public Guid BlobId { get; set; }
    [MaxLength(160)] public string OriginalFileName { get; set; } = "";
    [MaxLength(60)] public string ContentType { get; set; } = "";
    public long FileBytes { get; set; }
    [MaxLength(64)] public string Sha256 { get; set; } = "";
    [MaxLength(500)] public string Note { get; set; } = "";
    [MaxLength(64)] public string UploadedByUserId { get; set; } = "";
    [MaxLength(200)] public string UploadedByName { get; set; } = "";
    public DateTime UploadedAt { get; set; }
    public DateTime? VerifiedAt { get; set; }
    [MaxLength(64)] public string? VerifiedByUserId { get; set; }
    [MaxLength(200)] public string? VerifiedByName { get; set; }
    public DateTime? ReplacedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    [MaxLength(64)] public string? RevokedByUserId { get; set; }
    [MaxLength(200)] public string? RevokedByName { get; set; }
    [MaxLength(500)] public string? RevocationReason { get; set; }
}

[Table("EmployeeRecordEvents")]
public sealed class EmployeeRecordEvent
{
    public Guid Id { get; set; }
    public Guid DocumentId { get; set; }
    public EmployeeRecordDocument Document { get; set; } = default!;
    public Guid? RelatedVersionId { get; set; }
    public EmployeeRecordEventKind Action { get; set; }
    [MaxLength(64)] public string ActorUserId { get; set; } = "";
    [MaxLength(200)] public string ActorName { get; set; } = "";
    [MaxLength(500)] public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

public static class EmployeeRecordSchema
{
    public static void Configure(ModelBuilder model)
    {
        model.Entity<EmployeeRecordDocument>(entity =>
        {
            entity.HasOne<EmployeeProfile>().WithMany().HasForeignKey(x => x.EmployeeUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(x => new { x.EmployeeUserId, x.Kind, x.Version }).IsUnique();
            entity.HasIndex(x => new { x.EmployeeUserId, x.Kind }).IsUnique().HasFilter("\"ReplacedAt\" IS NULL AND \"RevokedAt\" IS NULL");
        });
        model.Entity<EmployeeRecordEvent>(entity =>
        {
            entity.HasOne(x => x.Document).WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<EmployeeRecordDocument>().WithMany().HasForeignKey(x => x.RelatedVersionId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(x => new { x.DocumentId, x.CreatedAt });
        });
    }
}
