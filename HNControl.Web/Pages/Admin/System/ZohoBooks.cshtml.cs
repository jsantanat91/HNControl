using System.ComponentModel.DataAnnotations;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace HNControl.Web.Pages.Admin.SystemPages;

[Authorize(Roles = AppRoles.Admin + "," + AppRoles.SuperAdmin)]
[ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
public sealed class ZohoBooksModel(ZohoBooksConnectionSettings settings, ZohoBooksEstimates estimates) : PageModel
{
    [BindProperty] public ConnectionInput Input { get; set; } = new();
    [BindProperty, MaxLength(32)] public string? EstimateId { get; set; }
    [TempData(Key = "ZohoBooksMessage")] public string? Message { get; set; }
    [TempData(Key = "ZohoBooksError")] public string? Error { get; set; }

    public sealed record ConnectionView(ConnectionInput Input, bool HasClientSecret, bool HasRefreshToken,
        bool HasStoredConnection, bool IsConfigured)
    {
        public string? EstimateId { get; init; }
    }

    public sealed class ConnectionInput
    {
        [Required, MaxLength(10)] public string DataCenter { get; set; } = "com";
        [Required, StringLength(32), RegularExpression("^[0-9]+$", ErrorMessage = "El ID de la organización debe ser numérico.")]
        public string OrganizationId { get; set; } = "";
        [Required, MaxLength(300)] public string ClientId { get; set; } = "";
        [MaxLength(2048)] public string? ClientSecret { get; set; }
        [MaxLength(2048)] public string? RefreshToken { get; set; }
        public Guid Revision { get; set; }
    }

    public IActionResult OnGet() => BackToConfiguration();

    internal static async Task<ConnectionView> ReadViewAsync(ZohoBooksConnectionSettings settings, CancellationToken ct)
    {
        var current = await settings.ReadAsync(ct);
        var input = new ConnectionInput
        {
            DataCenter = current.DataCenter,
            OrganizationId = current.OrganizationId,
            ClientId = current.ClientId,
            Revision = current.Revision
        };
        return new(input, current.ClientSecret.Length > 0, current.RefreshToken.Length > 0,
            current.Revision != Guid.Empty, current.IsConfigured);
    }

    public async Task<IActionResult> OnPostSaveAsync(CancellationToken ct)
    {
        if (!ModelState.IsValid)
        {
            Error = "Revisa la región, el ID numérico de la organización y el Client ID. Si capturas credenciales nuevas, pega el valor completo sin espacios adicionales.";
            return BackToConfiguration();
        }

        Error = await settings.SaveAsync(Input.DataCenter, Input.OrganizationId, Input.ClientId, Input.ClientSecret,
            Input.RefreshToken, Input.Revision, ct);
        if (Error is null) Message = "Conexión guardada. Ya puedes probarla.";
        return BackToConfiguration();
    }

    public async Task<IActionResult> OnPostTestAsync(CancellationToken ct)
    {
        var estimateId = EstimateId?.Trim();
        if (!string.IsNullOrEmpty(estimateId) && !ZohoBooksCredentials.IsNumericId(estimateId))
        {
            Error = "Introduce el ID numérico de una estimación de la organización configurada.";
            return BackToConfiguration();
        }

        try
        {
            await estimates.ListCustomersAsync(null, ct);
            if (!string.IsNullOrEmpty(estimateId))
                await estimates.GetAsync(estimateId, ct);
            Message = string.IsNullOrEmpty(estimateId)
                ? "Conexión verificada. Zoho Books respondió a la consulta de clientes."
                : "Conexión verificada. Zoho Books respondió a la consulta de clientes y devolvió el PDF de la estimación.";
        }
        catch (InvalidOperationException ex) { Error = ex.Message; }
        return BackToConfiguration();
    }

    private RedirectToPageResult BackToConfiguration() => RedirectToPage("./Configuration", new { tab = "zoho" });
}
