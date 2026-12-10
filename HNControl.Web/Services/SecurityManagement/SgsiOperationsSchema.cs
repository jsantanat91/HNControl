using HNControl.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Services.SecurityManagement;

public static class SgsiOperationsSchema
{
    public static void Configure(ModelBuilder builder)
    {
        builder.Entity<SgsiOperation>(entity =>
        {
            entity.ToTable("SgsiOperations");
            entity.HasIndex(x => new { x.Kind, x.Status, x.DueOn });
            entity.HasOne<SgsiOperation>().WithMany().HasForeignKey(x => x.RelatedOperationId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<SgsiOperationEvent>(entity =>
        {
            entity.ToTable("SgsiOperationEvents");
            entity.HasIndex(x => new { x.OperationId, x.Revision }).IsUnique();
            entity.HasOne<SgsiOperation>().WithMany().HasForeignKey(x => x.OperationId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
