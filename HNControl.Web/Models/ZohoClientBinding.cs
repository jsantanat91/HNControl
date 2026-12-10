using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Models;

[PrimaryKey(nameof(ClientId), nameof(OrganizationId), nameof(DataCenter))]
public sealed class ZohoClientBinding
{
    public Guid ClientId { get; set; }
    [MaxLength(32)] public string OrganizationId { get; set; } = "";
    [MaxLength(10)] public string DataCenter { get; set; } = "";
    [MaxLength(32)] public string? ContactId { get; set; }
    [MaxLength(40)] public string? Marker { get; set; }
    public bool IsProvisional { get; set; }
    public DateTime? CreationAttemptedAt { get; set; }
    [MaxLength(64)] public string? UpdatedByUserId { get; set; }
    [ConcurrencyCheck] public DateTime UpdatedAt { get; set; }
}

public static class ZohoClientBindingSchema
{
    public static void Configure(ModelBuilder model)
    {
        model.Entity<ZohoClientBinding>(entity =>
        {
            entity.ToTable("ZohoClientBindings");
            entity.HasOne<Client>().WithMany().HasForeignKey(x => x.ClientId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(x => new { x.OrganizationId, x.DataCenter, x.ContactId }).IsUnique().HasFilter("\"ContactId\" IS NOT NULL");
        });
    }
}
