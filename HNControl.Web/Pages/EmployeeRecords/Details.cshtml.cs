using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services.EmployeeRecords;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Pages.EmployeeRecords;

[Authorize(Policy = "EmployeeOnly")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestFormLimits(MultipartBodyLengthLimit = 26L * 1024 * 1024)]
public sealed class DetailsModel(EmployeeRecordService records, EmployeePhotoService photos, ApplicationDbContext db) : PageModel
{
    public sealed record ChecklistCard(string EmployeeId, bool Embedded, bool StorageConfigured,
        EmployeeRecordPermissions Permissions, EmployeeRecordSlot Slot);
    public sealed record Revocation(string EmployeeId, string? Panel, Guid VersionId, bool Current);

    public EmployeeRecordView Record { get; private set; } = default!;
    public bool StorageConfigured => records.StorageConfigured;
    public bool Embedded => Request.Query["panel"] == "1";
    public bool CanOpenAdminProfile => AppRoles.IsGlobalAdmin(User);
    [TempData] public string? Notice { get; set; }
    [TempData] public string? Error { get; set; }

    public ChecklistCard ForSlot(EmployeeRecordSlot slot) => new(Record.EmployeeId, Embedded, StorageConfigured, Record.Permissions, slot);
    public static bool CanPreview(string contentType) => contentType is "image/jpeg" or "image/png";

    public async Task<IActionResult> OnGetAsync(string userId, CancellationToken ct)
    {
        if (!(await records.GetPermissionsAsync(User, ct)).CanView) return Forbid();
        try
        {
            var record = await records.ReadAsync(User, userId, ct);
            if (record == null) return NotFound();
            Record = record;
            Response.Headers["Referrer-Policy"] = "no-referrer";
            return Page();
        }
        catch (UnauthorizedAccessException) { return Forbid(); }
        catch (KeyNotFoundException) { return NotFound(); }
    }

    public async Task<IActionResult> OnGetPhotoAsync(string userId, CancellationToken ct)
    {
        if (!(await records.GetPermissionsAsync(User, ct)).CanView) return Forbid();
        var photo = await db.EmployeeProfiles.AsNoTracking().Where(x => x.UserId == userId)
            .Select(x => new { StoragePath = x.ProfilePhotoStoragePath, Name = x.ProfilePhotoOriginalFileName }).SingleOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(photo?.StoragePath)) return NotFound();
        try
        {
            var (stream, contentType, _) = await photos.OpenAsync(photo.StoragePath, photo.Name);
            HardenFileResponse();
            return File(stream, contentType);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or InvalidOperationException or UnauthorizedAccessException)
        {
            return NotFound();
        }
    }

    public async Task<IActionResult> OnPostPhotoAsync(string userId, IFormFile? file, CancellationToken ct)
    {
        if (!(await records.GetPermissionsAsync(User, ct)).CanEdit) return Forbid();
        if (!ModelState.IsValid || file is not { Length: > 0 })
        {
            Error = "Selecciona una foto para actualizar el expediente.";
            return ReturnToRecord(userId);
        }
        try
        {
            if (!await photos.ReplaceAsync(userId, file, ct)) return NotFound();
            Notice = "Foto del empleado actualizada.";
        }
        catch (InvalidOperationException ex) { Error = ex.Message; }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or UnauthorizedAccessException)
        {
            Error = "No se pudo guardar la foto en el almacenamiento privado.";
        }
        return ReturnToRecord(userId);
    }

    public Task<IActionResult> OnGetPreviewAsync(string userId, Guid versionId, CancellationToken ct) => OpenAsync(userId, versionId, false, ct);
    public Task<IActionResult> OnGetDownloadAsync(string userId, Guid versionId, CancellationToken ct) => OpenAsync(userId, versionId, true, ct);

    public Task<IActionResult> OnPostUploadAsync(string userId, EmployeeRecordDocumentKind kind, Guid? expectedCurrentId,
        IFormFile? file, string? note, CancellationToken ct) => UpdateAsync(userId, false, async () =>
        {
            if (file is not { Length: > 0 }) throw new EmployeeRecordException("Selecciona el archivo del documento.");
            await records.UploadAsync(User, userId, kind, expectedCurrentId, file, note, ct);
            return expectedCurrentId.HasValue ? "Nueva versión guardada." : "Documento guardado.";
        }, ct);

    public Task<IActionResult> OnPostVerifyAsync(string userId, Guid versionId, CancellationToken ct) =>
        UpdateAsync(userId, false, async () =>
        {
            await records.VerifyAsync(User, userId, versionId, ct);
            return "Documento verificado.";
        }, ct);

    public Task<IActionResult> OnPostRevokeAsync(string userId, Guid versionId, string? reason, CancellationToken ct) =>
        UpdateAsync(userId, true, async () =>
        {
            await records.RevokeAsync(User, userId, versionId, reason, ct);
            return "Acceso al documento revocado.";
        }, ct);

    private async Task<IActionResult> OpenAsync(string userId, Guid versionId, bool download, CancellationToken ct)
    {
        try
        {
            if (versionId == Guid.Empty) return NotFound();
            var result = await records.OpenAsync(User, userId, versionId, download, ct);
            if (result == null) return NotFound();
            HardenFileResponse();
            return download || !CanPreview(result.ContentType)
                ? File(result.Content, "application/octet-stream", result.FileName)
                : File(result.Content, result.ContentType);
        }
        catch (UnauthorizedAccessException) { return Forbid(); }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (EmployeeRecordStorageException ex) { Error = ex.Message; return ReturnToRecord(userId); }
        catch (EmployeeRecordException ex) { Error = ex.Message; return ReturnToRecord(userId); }
    }

    private async Task<IActionResult> UpdateAsync(string userId, bool revoke, Func<Task<string>> update, CancellationToken ct)
    {
        var permission = await records.GetPermissionsAsync(User, ct);
        if (revoke ? !permission.CanRevoke : !permission.CanEdit) return Forbid();
        if (!ModelState.IsValid) return BadRequest();
        try { Notice = await update(); }
        catch (UnauthorizedAccessException) { return Forbid(); }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (EmployeeRecordStorageException ex) { Error = ex.Message; }
        catch (EmployeeRecordException ex) { Error = ex.Message; }
        return ReturnToRecord(userId);
    }

    private RedirectToPageResult ReturnToRecord(string userId) => RedirectToPage("./Details", new { userId, panel = Embedded ? "1" : null });

    private void HardenFileResponse()
    {
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";
    }
}
