using System.Security.Cryptography;
using System.Text;
using HNControl.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Services.EmployeeRecords;

public sealed class EmployeePhotoService(ApplicationDbContext db, IFileStorage storage)
{
    private static readonly string[] Extensions = [".jpg", ".jpeg", ".png", ".webp"];
    public const int MaxBytes = 5 * 1024 * 1024;

    public static async Task<string?> ValidationErrorAsync(IFormFile file, CancellationToken ct)
    {
        if (file.Length is < 12 or > MaxBytes) return "Selecciona una imagen válida de hasta 5 MB.";
        var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
        if (!Extensions.Contains(extension)) return "Selecciona una foto JPG, PNG o WebP.";

        await using var stream = file.OpenReadStream();
        var header = new byte[12];
        try { await stream.ReadExactlyAsync(header, ct); }
        catch (EndOfStreamException) { return "La foto está incompleta."; }

        var valid = extension switch
        {
            ".jpg" or ".jpeg" => header.AsSpan(0, 3).SequenceEqual(new byte[] { 0xff, 0xd8, 0xff }),
            ".png" => header.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a }),
            ".webp" => header.AsSpan(0, 4).SequenceEqual("RIFF"u8) && header.AsSpan(8, 4).SequenceEqual("WEBP"u8),
            _ => false
        };
        return valid ? null : "El contenido de la foto no corresponde al formato seleccionado.";
    }

    public async Task<bool> ReplaceAsync(string userId, IFormFile file, CancellationToken ct)
    {
        if (await ValidationErrorAsync(file, ct) is { } error) throw new InvalidOperationException(error);
        var profile = await db.EmployeeProfiles.AsNoTracking().Where(x => x.UserId == userId)
            .Select(x => new { x.ProfilePhotoStoragePath }).SingleOrDefaultAsync(ct);
        if (profile is null) return false;

        var userFolder = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userId))).ToLowerInvariant();
        var (path, _, _, _) = await storage.SaveFileAsync(file, $"employees/{userFolder}/profile",
            $"photo_{Guid.NewGuid():N}", Extensions, MaxBytes);
        var updated = await db.EmployeeProfiles
            .Where(x => x.UserId == userId && x.ProfilePhotoStoragePath == profile.ProfilePhotoStoragePath)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ProfilePhotoStoragePath, path)
                .SetProperty(x => x.ProfilePhotoContentType, ContentType(path))
                .SetProperty(x => x.ProfilePhotoOriginalFileName, Path.GetFileName(path))
                .SetProperty(x => x.UpdatedAt, DateTime.UtcNow), ct);
        if (updated != 1)
        {
            await storage.DeleteIfExistsAsync(path);
            throw new InvalidOperationException("La foto cambió mientras se procesaba. Abre el expediente y vuelve a intentar.");
        }
        if (profile.ProfilePhotoStoragePath is { } oldPath && IsProfilePath(oldPath)) await storage.DeleteIfExistsAsync(oldPath);
        return true;
    }

    public Task<(Stream stream, string contentType, string downloadName)> OpenAsync(string? storagePath, string? originalName)
    {
        if (storagePath is null || !IsProfilePath(storagePath) || !Extensions.Contains(Path.GetExtension(storagePath).ToLowerInvariant()))
            throw new FileNotFoundException();
        return storage.OpenAsync(storagePath, string.IsNullOrWhiteSpace(originalName) ? "foto-empleado" : originalName);
    }

    private static bool IsProfilePath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Contains('\\') || path.Contains(':')) return false;
        var pieces = path.Split('/');
        return pieces.Length == 4 && pieces[0] == "employees" && pieces[2] == "profile"
            && pieces[1] is not ("" or "." or "..") && pieces[3] is not ("" or "." or "..");
    }

    private static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".webp" => "image/webp",
        _ => "image/jpeg"
    };
}
