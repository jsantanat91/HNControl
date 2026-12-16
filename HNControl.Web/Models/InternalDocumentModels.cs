using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace HNControl.Web.Models;

public enum InternalDocumentLibrary { General = 1, Noc, Hr, Finance }
public enum InternalDocumentKind { Policy = 1, Regulation, Procedure, Template, Evidence }
public enum InternalDocumentState { Draft = 1, InReview, Published }
public enum InternalDocumentEventKind { Created = 1, Revised, Submitted, Returned, Published, Archived, Downloaded, Restored }

[Table("InternalDocuments")]
public sealed class InternalDocument
{
    [Key] public Guid Id { get; set; }
    public InternalDocumentLibrary Library { get; set; }
    public int RevisionNumber { get; set; }
    [ConcurrencyCheck] public int WorkflowVersion { get; set; }
    public int? PublishedRevisionNumber { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? ArchivedAt { get; set; }
    public List<InternalDocumentRevision> Revisions { get; set; } = [];
}

[Table("InternalDocumentRevisions")]
public sealed class InternalDocumentRevision
{
    [Key] public Guid Id { get; set; }
    public Guid DocumentId { get; set; }
    public InternalDocument Document { get; set; } = default!;
    public int Number { get; set; }
    [MaxLength(180)] public string Title { get; set; } = "";
    public InternalDocumentKind Kind { get; set; }
    [MaxLength(360)] public string Tags { get; set; } = "";
    [MaxLength(256)] public string OwnerUserId { get; set; } = "";
    [MaxLength(200)] public string OwnerName { get; set; } = "";
    [MaxLength(1000)] public string ChangeNote { get; set; } = "";
    public Guid BlobId { get; set; }
    [MaxLength(160)] public string FileName { get; set; } = "";
    public long FileBytes { get; set; }
    [MaxLength(64)] public string Sha256 { get; set; } = "";
    public InternalDocumentState State { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? PublishedAt { get; set; }
}

[Table("InternalDocumentEvents")]
public sealed class InternalDocumentEvent
{
    [Key] public Guid Id { get; set; }
    public Guid DocumentId { get; set; }
    public Guid RevisionId { get; set; }
    public InternalDocumentRevision Revision { get; set; } = default!;
    public InternalDocumentEventKind Kind { get; set; }
    [MaxLength(256)] public string ActorUserId { get; set; } = "";
    [MaxLength(256)] public string ActorName { get; set; } = "";
    [MaxLength(1000)] public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

public static class InternalDocumentLabels
{
    public static string Name(this InternalDocumentLibrary library) => library switch
    {
        InternalDocumentLibrary.General => "General",
        InternalDocumentLibrary.Noc => "NOC",
        InternalDocumentLibrary.Hr => "Recursos Humanos",
        InternalDocumentLibrary.Finance => "Finanzas",
        _ => ""
    };

    public static string Name(this InternalDocumentKind kind) => kind switch
    {
        InternalDocumentKind.Policy => "Política interna",
        InternalDocumentKind.Regulation => "Reglamento",
        InternalDocumentKind.Procedure => "Procedimiento",
        InternalDocumentKind.Template => "Formato",
        InternalDocumentKind.Evidence => "Evidencia",
        _ => ""
    };

    public static string Name(this InternalDocumentState state) => state switch
    {
        InternalDocumentState.Draft => "Borrador",
        InternalDocumentState.InReview => "En revisión",
        InternalDocumentState.Published => "Publicada",
        _ => ""
    };

    public static string Name(this InternalDocumentEventKind kind) => kind switch
    {
        InternalDocumentEventKind.Created => "Borrador creado",
        InternalDocumentEventKind.Revised => "Nueva revisión preparada",
        InternalDocumentEventKind.Submitted => "Enviada a revisión",
        InternalDocumentEventKind.Returned => "Devuelta a borrador",
        InternalDocumentEventKind.Published => "Aprobada y publicada",
        InternalDocumentEventKind.Archived => "Documento archivado",
        InternalDocumentEventKind.Downloaded => "Descarga autorizada",
        InternalDocumentEventKind.Restored => "Documento reactivado",
        _ => ""
    };
}
