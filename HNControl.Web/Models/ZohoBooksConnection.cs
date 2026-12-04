using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace HNControl.Web.Models;

public sealed class ZohoBooksConnection
{
    public const int SettingsId = 1;

    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public int Id { get; set; } = SettingsId;

    [MaxLength(10)] public string DataCenter { get; set; } = "com";
    [MaxLength(32)] public string OrganizationId { get; set; } = "";
    [MaxLength(300)] public string ClientId { get; set; } = "";
    public string ClientSecretProtected { get; set; } = "";
    public string RefreshTokenProtected { get; set; } = "";
    [ConcurrencyCheck] public Guid Revision { get; set; } = Guid.NewGuid();
}
