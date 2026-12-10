using HNControl.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Services.InternalDocuments;

public static class InternalDocumentSchema
{
    public static void Configure(ModelBuilder model)
    {
        model.Entity<InternalDocument>().HasIndex(x => new { x.Library, x.ArchivedAt, x.UpdatedAt });
        model.Entity<InternalDocumentRevision>(entity =>
        {
            entity.HasOne(x => x.Document).WithMany(x => x.Revisions)
                .HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(x => new { x.DocumentId, x.Number }).IsUnique();
        });
        model.Entity<InternalDocumentEvent>(entity =>
        {
            entity.HasOne(x => x.Revision).WithMany().HasForeignKey(x => x.RevisionId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(x => new { x.DocumentId, x.CreatedAt });
        });
    }
}
