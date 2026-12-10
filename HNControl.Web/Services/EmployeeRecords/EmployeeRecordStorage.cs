using System.Security.Cryptography;
using System.Xml;

namespace HNControl.Web.Services.EmployeeRecords;

public sealed record EmployeeRecordStoredFile(Guid BlobId, string Name, long Bytes, string Sha256, string ContentType);

public sealed class EmployeeRecordStorageException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class EmployeeRecordStorage(IHttpClientFactory clients, IConfiguration configuration)
{
    private readonly NextcloudProjectDocuments.EmployeeRecordDav dav = new(clients, configuration);
    public const int MaxBytes = NextcloudProjectDocuments.MaxUploadBytes;
    public bool IsConfigured => dav.IsConfigured;

    public async Task<EmployeeRecordStoredFile> SaveAsync(Guid recordId, IFormFile file, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (recordId == Guid.Empty) throw new ArgumentException("La referencia del expediente no es válida.", nameof(recordId));
        var contentType = SupportedType(file.FileName);
        if (file.Length is <= 0 or > MaxBytes || contentType is null)
            throw new EmployeeRecordStorageException("Selecciona un archivo PDF, JPG o PNG de hasta 25 MB con un nombre válido.");

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            await using var stream = file.OpenReadStream();
            await using var content = await ReadExactAsync(stream, (int)file.Length, timeout.Token);
            if (!MatchesType(content, contentType))
                throw new EmployeeRecordStorageException("El contenido del archivo no corresponde al tipo PDF, JPG o PNG seleccionado.");

            var hash = Convert.ToHexString(Sha256(content)).ToLowerInvariant();
            var blobId = Guid.NewGuid();
            await dav.PutAsync(recordId, blobId, content, content.Length, timeout.Token);
            return new(blobId, file.FileName, file.Length, hash, contentType);
        }
        catch (Exception ex) when (StorageUnavailable(ex, ct))
        {
            throw new EmployeeRecordStorageException("No se pudo guardar el archivo del expediente en Nextcloud.", ex);
        }
    }

    public async Task<MemoryStream> OpenVerifiedAsync(Guid recordId, Guid blobId, string fileName, long bytes, string sha256,
        CancellationToken ct)
    {
        var contentType = SupportedType(fileName);
        if (recordId == Guid.Empty || blobId == Guid.Empty || bytes is <= 0 or > MaxBytes || contentType is null ||
            sha256 is not { Length: 64 } || !sha256.All(Uri.IsHexDigit))
            throw new EmployeeRecordStorageException("La referencia o los datos de integridad del archivo no son válidos.");

        MemoryStream? content = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            using var remote = await dav.OpenAsync(recordId, blobId, timeout.Token)
                ?? throw new EmployeeRecordStorageException("El archivo del expediente no está disponible.");
            if (remote.Content.Headers.ContentLength is long actual && actual != bytes)
                throw new EmployeeRecordStorageException("El tamaño del archivo no coincide con el registrado.");

            await using var stream = await remote.Content.ReadAsStreamAsync(timeout.Token);
            content = await ReadExactAsync(stream, (int)bytes, timeout.Token);
            if (!CryptographicOperations.FixedTimeEquals(Sha256(content), Convert.FromHexString(sha256)) ||
                !MatchesType(content, contentType))
                throw new EmployeeRecordStorageException("No se pudo verificar la integridad del archivo del expediente.");
            return content;
        }
        catch (Exception ex)
        {
            if (content is not null) await content.DisposeAsync();
            if (!StorageUnavailable(ex, ct)) throw;
            throw new EmployeeRecordStorageException("No se pudo abrir el archivo del expediente en Nextcloud.", ex);
        }
    }

    /// <summary>Only call after confirming that the new blob has no committed database reference.</summary>
    internal async Task DeleteUncommittedAsync(Guid recordId, Guid blobId, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await dav.DeleteUncommittedAsync(recordId, blobId, timeout.Token);
        }
        catch (Exception ex) when (StorageUnavailable(ex, ct))
        {
            throw new EmployeeRecordStorageException("Quedó pendiente limpiar la carga sin registrar del expediente.", ex);
        }
    }

    private static async Task<MemoryStream> ReadExactAsync(Stream source, int length, CancellationToken ct)
    {
        var target = new MemoryStream(length);
        try
        {
            target.SetLength(length);
            var bytes = target.GetBuffer().AsMemory(0, length);
            while (!bytes.IsEmpty)
            {
                var read = await source.ReadAsync(bytes, ct);
                if (read == 0) throw new EmployeeRecordStorageException("El archivo recibido está incompleto.");
                bytes = bytes[read..];
            }
            if (await source.ReadAsync(new byte[1], ct) != 0)
                throw new EmployeeRecordStorageException("El archivo recibido excede el tamaño registrado.");
            return target;
        }
        catch
        {
            await target.DisposeAsync();
            throw;
        }
    }

    private static byte[] Sha256(MemoryStream stream) => SHA256.HashData(stream.GetBuffer().AsSpan(0, (int)stream.Length));

    private static string? SupportedType(string? name)
    {
        if (!NextcloudProjectDocuments.IsSafeName(name)) return null;
        return Path.GetExtension(name)?.ToLowerInvariant() switch
        {
            ".pdf" => "application/pdf",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            _ => null
        };
    }

    private static bool MatchesType(MemoryStream stream, string expected)
    {
        var data = stream.GetBuffer().AsSpan(0, (int)stream.Length);
        return expected switch
        {
            "application/pdf" => IsPdf(data),
            "image/jpeg" => data.Length >= 5 && data.StartsWith(new byte[] { 0xff, 0xd8, 0xff })
                && data.EndsWith(new byte[] { 0xff, 0xd9 }),
            "image/png" => data.Length >= 45 && data.StartsWith(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a })
                && data[12..16].SequenceEqual("IHDR"u8)
                && data.EndsWith(new byte[] { 0, 0, 0, 0, 0x49, 0x45, 0x4e, 0x44, 0xae, 0x42, 0x60, 0x82 }),
            _ => false
        };
    }

    private static bool IsPdf(ReadOnlySpan<byte> data)
    {
        if (data.Length < 14 || !data.StartsWith("%PDF-"u8) || data[5] is not ((byte)'1' or (byte)'2') ||
            data[6] != (byte)'.' || data[7] is < (byte)'0' or > (byte)'9') return false;
        var tail = data[Math.Max(8, data.Length - 1024)..];
        var end = tail.LastIndexOf("%%EOF"u8);
        if (end < 0) return false;
        foreach (var value in tail[(end + 5)..])
        {
            if (value is not (0 or 9 or 10 or 12 or 13 or 32)) return false;
        }
        return true;
    }

    private static bool StorageUnavailable(Exception ex, CancellationToken ct) => !ct.IsCancellationRequested
        && ex is HttpRequestException or XmlException or InvalidOperationException or IOException or OperationCanceledException;
}
