using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace HNControl.Web.Models;

public sealed class ClientBillingProfile : IValidatableObject
{
    [StringLength(100)] public string? DisplayName { get; set; }
    [StringLength(200)] public string? LegalName { get; set; }
    [StringLength(100)] public string? FirstName { get; set; }
    [StringLength(100)] public string? LastName { get; set; }
    [StringLength(50)] public string? Mobile { get; set; }
    [StringLength(255)] public string? Street2 { get; set; }
    [StringLength(100)] public string? City { get; set; }
    [StringLength(100)] public string? State { get; set; }
    [StringLength(100)] public string? Country { get; set; }
    [RegularExpression("home_country_mexico|border_region_mexico")]
    public string? TaxTreatment { get; set; }
    [RegularExpression("es|en")] public string? Language { get; set; }
    [Range(0, 365)] public int? PaymentDays { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Value(FirstName) == null && (Value(LastName) != null || Value(Mobile) != null))
            yield return new("Completa el nombre del contacto para guardar sus apellidos o móvil.", [nameof(FirstName)]);
    }

    public static ClientBillingProfile Read(Client client) => string.IsNullOrWhiteSpace(client.ZohoBillingProfileJson)
        ? new() : JsonSerializer.Deserialize<ClientBillingProfile>(client.ZohoBillingProfileJson) ?? new();

    public string FiscalName(Client client) => Value(LegalName) ?? client.Name.Trim();

    public void Save(Client client)
    {
        DisplayName = Value(DisplayName);
        LegalName = Value(LegalName);
        FirstName = Value(FirstName);
        LastName = Value(LastName);
        Mobile = Value(Mobile);
        Street2 = Value(Street2);
        City = Value(City);
        State = Value(State);
        Country = Value(Country);
        TaxTreatment = Value(TaxTreatment);
        Language = Value(Language);
        client.ZohoBillingProfileJson = JsonSerializer.Serialize(this,
            new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
        if (FirstName != null)
        {
            var fullName = string.Join(' ', new[] { FirstName, LastName }.Where(x => x != null));
            client.ContactName = fullName[..Math.Min(fullName.Length, 120)];
        }
    }

    internal static string? Value(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
