using System.Security.Claims;
using System.Xml;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Pages.Projects;

[Authorize(Policy = "EmployeeOnly")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(NextcloudProjectDocuments.MaxUploadBytes + 64 * 1024)]
[RequestFormLimits(MultipartBodyLengthLimit = NextcloudProjectDocuments.MaxUploadBytes + 64 * 1024)]
public sealed class DocumentsModel(ApplicationDbContext db, IActionAccessService actions, NextcloudProjectDocuments documents,
    ILogger<DocumentsModel> logger) : PageModel
{
    public Project Project { get; private set; } = default!;
    public bool Configured => documents.IsConfigured;
    public bool CanWrite { get; private set; }
    public string Folder { get; private set; } = "";
    public string[] FolderParts { get; private set; } = [];
    public NextcloudProjectDocuments.Listing? Listing { get; private set; }
    public string? VersionFile { get; private set; }
    public NextcloudProjectDocuments.VersionListing? History { get; private set; }
    [TempData] public string? Notice { get; set; }
    [TempData] public string? Error { get; set; }

    public async Task<IActionResult> OnGetAsync(Guid id, string? folder, CancellationToken ct, string? name = null)
    {
        var blocked = await LoadProjectAsync(id, ct);
        if (blocked != null) return blocked;
        try
        {
            SetFolder(folder);
            if (name is not null)
            {
                if (!NextcloudProjectDocuments.IsSafeName(name)) return BadRequest("El nombre del archivo no es válido.");
                VersionFile = name;
                if (Configured) History = await documents.ListVersionsAsync(id, Folder, name, ct);
            }
            else if (Configured) Listing = await documents.ListAsync(id, Folder, ct);
        }
        catch (ArgumentException) { return BadRequest("La ruta de carpeta no es válida."); }
        catch (Exception ex) when (IsDavFailure(ex, ct))
        {
            RecordFailure(ex, id);
            Error = name is null ? "No se pudo abrir la carpeta en Nextcloud." : "No se pudo consultar el historial de versiones en Nextcloud.";
        }
        return Page();
    }

    public async Task<IActionResult> OnGetDownloadAsync(Guid id, string? folder, string? name, CancellationToken ct, string? version = null)
    {
        var blocked = await LoadProjectAsync(id, ct);
        if (blocked != null) return blocked;
        if (!Configured) return StatusCode(503, "El expediente todavía no tiene conexión con Nextcloud.");
        if (!NextcloudProjectDocuments.IsSafeName(name)) return BadRequest("El nombre del archivo no es válido.");
        HttpResponseMessage? response = null;
        try
        {
            SetFolder(folder);
            response = version is null ? await documents.OpenDownloadAsync(id, Folder, name!, ct)
                : await documents.OpenVersionDownloadAsync(id, Folder, name!, version, ct);
            if (response == null) return NotFound();
            var stream = await response.Content.ReadAsStreamAsync(ct);
            Response.RegisterForDispose(response);
            Response.Headers["X-Content-Type-Options"] = "nosniff";
            var downloadName = version is null ? name! : $"{Path.GetFileNameWithoutExtension(name)}-revision-{version}{Path.GetExtension(name)}";
            return File(stream, "application/octet-stream", downloadName);
        }
        catch (ArgumentException) { response?.Dispose(); return BadRequest("La ruta de carpeta no es válida."); }
        catch (Exception ex) when (IsDavFailure(ex, ct))
        {
            response?.Dispose();
            RecordFailure(ex, id);
            Error = "No se pudo descargar el archivo desde Nextcloud.";
            return RedirectToPage(new { id, folder = Folder, name = version is null ? null : name });
        }
        catch { response?.Dispose(); throw; }
    }

    public async Task<IActionResult> OnPostUploadVersionAsync(Guid id, string? folder, string? name, string? etag, IFormFile? document, CancellationToken ct)
    {
        var blocked = await LoadProjectAsync(id, ct);
        if (blocked is not null) return blocked;
        if (!CanWrite) return Forbid();
        if (!NextcloudProjectDocuments.IsSafeName(name)) return BadRequest("El nombre del archivo no es válido.");
        try { SetFolder(folder); }
        catch (ArgumentException) { return BadRequest("La ruta de carpeta no es válida."); }
        if (document is not { Length: > 0 and <= NextcloudProjectDocuments.MaxUploadBytes })
        {
            Error = "Selecciona un archivo de hasta 25 MB que no esté vacío.";
            return RedirectToPage(new { id, folder = Folder, name });
        }
        if (!string.Equals(Path.GetExtension(name), Path.GetExtension(document.FileName), StringComparison.OrdinalIgnoreCase))
        {
            Error = "Selecciona un archivo del mismo tipo para guardar una revisión.";
            return RedirectToPage(new { id, folder = Folder, name });
        }
        try
        {
            await using var content = document.OpenReadStream();
            await documents.UploadVersionAsync(id, Folder, name!, etag ?? "", content, document.Length, ct);
        }
        catch (Exception ex) when (IsDavFailure(ex, ct) || ex is ArgumentException) { return WriteError(id, ex, name); }
        Notice = "Nueva revisión guardada como versión vigente.";
        await LogEventAsync(id, $"Nueva revisión de {name}", ct);
        return RedirectToPage(new { id, folder = Folder, name });
    }

    public async Task<IActionResult> OnPostRestoreVersionAsync(Guid id, string? folder, string? name, string? version, string? etag,
        bool confirm, CancellationToken ct)
    {
        var blocked = await LoadProjectAsync(id, ct);
        if (blocked is not null) return blocked;
        if (!CanWrite) return Forbid();
        if (!NextcloudProjectDocuments.IsSafeName(name)) return BadRequest("El nombre del archivo no es válido.");
        try { SetFolder(folder); }
        catch (ArgumentException) { return BadRequest("La ruta de carpeta no es válida."); }
        if (!confirm)
        {
            Error = "Confirma qué versión quieres recuperar como vigente.";
            return RedirectToPage(new { id, folder = Folder, name });
        }
        try { await documents.RestoreVersionAsync(id, Folder, name!, version ?? "", etag ?? "", ct); }
        catch (Exception ex) when (IsDavFailure(ex, ct) || ex is ArgumentException) { return WriteError(id, ex, name); }
        Notice = "La revisión seleccionada se recuperó como versión vigente.";
        await LogEventAsync(id, $"Versión {version} recuperada: {name}", ct);
        return RedirectToPage(new { id, folder = Folder, name });
    }

    public async Task<IActionResult> OnPostUploadAsync(Guid id, string? folder, IFormFile? document, CancellationToken ct)
    {
        var blocked = await LoadProjectAsync(id, ct);
        if (blocked != null) return blocked;
        if (!CanWrite) return Forbid();
        try { SetFolder(folder); }
        catch (ArgumentException) { return BadRequest("La ruta de carpeta no es válida."); }
        if (document is not { Length: > 0 and <= NextcloudProjectDocuments.MaxUploadBytes })
        {
            Error = "Selecciona un archivo de hasta 25 MB que no esté vacío.";
            return RedirectToPage(new { id, folder = Folder });
        }
        try
        {
            await using var contents = document.OpenReadStream();
            await documents.UploadAsync(id, Folder, document.FileName, contents, document.Length, ct);
        }
        catch (Exception ex) when (IsDavFailure(ex, ct) || ex is ArgumentException) { return WriteError(id, ex); }
        Notice = $"Archivo guardado: {document.FileName}.";
        await LogEventAsync(id, $"Archivo incorporado: {document.FileName}", ct);
        return RedirectToPage(new { id, folder = Folder });
    }

    public async Task<IActionResult> OnPostPrepareAsync(Guid id, string? returnTo,
        [FromServices] ProjectWorkspaceProvisioner provisioner, CancellationToken ct)
    {
        var blocked = await LoadProjectAsync(id, ct);
        if (blocked != null) return blocked;
        if (!CanWrite) return Forbid();

        var state = await provisioner.PrepareDocumentsAsync(id, ct);
        if (state == ProjectWorkspaceProvisioner.State.Ready) Notice = "Carpeta privada preparada.";
        else if (state == ProjectWorkspaceProvisioner.State.NotConfigured) Error = "La conexión de documentos está pendiente de configuración.";
        else Error = "No se pudo preparar la carpeta. Intenta de nuevo desde el expediente.";

        return returnTo == "workspace"
            ? RedirectToPage("./Workspace", null, new { id }, "integraciones")
            : RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostCreateFolderAsync(Guid id, string? folder, string? name, CancellationToken ct)
    {
        var blocked = await LoadProjectAsync(id, ct);
        if (blocked != null) return blocked;
        if (!CanWrite) return Forbid();
        try { SetFolder(folder); }
        catch (ArgumentException) { return BadRequest("La ruta de carpeta no es válida."); }
        var cleanName = name?.Trim() ?? "";
        try { await documents.CreateFolderAsync(id, Folder, cleanName, ct); }
        catch (Exception ex) when (IsDavFailure(ex, ct) || ex is ArgumentException) { return WriteError(id, ex); }
        Notice = $"Carpeta creada: {cleanName}.";
        await LogEventAsync(id, $"Carpeta de documentos creada: {cleanName}", ct);
        return RedirectToPage(new { id, folder = Folder });
    }

    private async Task<IActionResult?> LoadProjectAsync(Guid id, CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking().Include(x => x.Client).FirstOrDefaultAsync(x => x.Id == id, ct);
        if (project == null) return NotFound();
        var canManage = AppRoles.IsGlobalAdmin(User) || await actions.HasActionAsync(User, AppActions.ProjectsEdit);
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!canManage && (string.IsNullOrEmpty(userId) || project.AssignedUserId != userId)) return Forbid();
        Project = project;
        CanWrite = canManage && project.Status == ProjectStatus.Open;
        return null;
    }

    private void SetFolder(string? value)
    {
        FolderParts = NextcloudProjectDocuments.FolderSegments(value);
        Folder = string.Join('/', FolderParts);
    }

    private async Task LogEventAsync(Guid id, string action, CancellationToken ct)
    {
        var who = User.Identity?.Name ?? User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "Usuario interno";
        var item = new ProjectWorkspaceEvent { Id = Guid.NewGuid(), ProjectId = id, Actor = who[..Math.Min(who.Length, 256)],
            Action = action, CreatedAt = DateTime.UtcNow };
        db.Set<ProjectWorkspaceEvent>().Add(item);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Documento de proyecto {ProjectId} guardado sin registrar el evento en Control", id);
            Error = "El cambio se guardó en Nextcloud, pero no se pudo registrar en el historial del expediente.";
        }
    }

    private static bool IsDavFailure(Exception ex, CancellationToken ct) => !ct.IsCancellationRequested
        && ex is HttpRequestException or InvalidOperationException or XmlException or OperationCanceledException or IOException;

    private IActionResult WriteError(Guid id, Exception ex, string? name = null)
    {
        if (ex is ArgumentException or InvalidOperationException) Error = ex.Message;
        else { RecordFailure(ex, id); Error = "No se pudo guardar el cambio en Nextcloud. Revisa el expediente antes de reintentar."; }
        return RedirectToPage(new { id, folder = Folder, name });
    }

    private void RecordFailure(Exception ex, Guid id) => logger.LogWarning(ex, "No se pudo consultar Nextcloud para el proyecto {ProjectId}", id);
}
