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
    [TempData] public string? Message { get; set; }
    [TempData] public string? Error { get; set; }
    public bool HasClientSecret { get; private set; }
    public bool HasRefreshToken { get; private set; }
    public bool HasStoredConnection { get; private set; }
    public bool IsConfigured { get; private set; }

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

    public async Task OnGetAsync(CancellationToken ct)
    {
        var current = await settings.ReadAsync(ct);
        Input = new ConnectionInput
        {
            DataCenter = current.DataCenter,
            OrganizationId = current.OrganizationId,
            ClientId = current.ClientId,
            Revision = current.Revision
        };
        HasClientSecret = current.ClientSecret.Length > 0;
        HasRefreshToken = current.RefreshToken.Length > 0;
        HasStoredConnection = current.Revision != Guid.Empty;
        IsConfigured = current.IsConfigured;
    }

    public async Task<IActionResult> OnPostSaveAsync(CancellationToken ct)
    {
        if (!ModelState.IsValid)
        {
            Error = "Revisa la región, el ID numérico de la organización y el Client ID. Si capturas credenciales nuevas, pega el valor completo sin espacios adicionales.";
            return RedirectToPage();
        }

        Error = await settings.SaveAsync(Input.DataCenter, Input.OrganizationId, Input.ClientId, Input.ClientSecret,
            Input.RefreshToken, Input.Revision, ct);
        if (Error is null) Message = "Conexión guardada. Puedes verificarla con el ID de una estimación.";
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostTestAsync(CancellationToken ct)
    {
        var estimateId = EstimateId?.Trim();
        if (!ZohoBooksCredentials.IsNumericId(estimateId))
        {
            Error = "Introduce el ID numérico de una estimación de la organización configurada.";
            return RedirectToPage();
        }

        try
        {
            await estimates.GetAsync(estimateId!, ct);
            Message = "Conexión verificada. Se pudo leer la estimación y descargar su PDF.";
        }
        catch (InvalidOperationException ex) { Error = ex.Message; }
        return RedirectToPage();
    }
}
