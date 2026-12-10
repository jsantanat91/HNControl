using System.Net;
using System.Security.Cryptography;
using System.Xml;
using HNControl.Web.Models;

namespace HNControl.Web.Services.InternalDocuments;

public sealed class InternalDocumentStorage(IHttpClientFactory clients, IConfiguration configuration)
{
    public const int MaxBytes = NextcloudProjectDocuments.MaxUploadBytes;
    private readonly NextcloudProjectDocuments.InternalLibraryDav dav = new(clients, configuration);
    public bool IsConfigured => dav.IsConfigured;
    public sealed record StoredFile(Guid BlobId, string Name, long Bytes, string Sha256);

    internal async Task<StoredFile> SaveAsync(InternalDocumentLibrary library, Guid id, IFormFile file, CancellationToken ct)
    {
        if (file.Length is <= 0 or > MaxBytes || !NextcloudProjectDocuments.IsSafeName(file.FileName))
            throw new InternalDocumentException("Selecciona un archivo de hasta 25 MB con un nombre válido.");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            var blob = Guid.NewGuid();
            await using var stream = file.OpenReadStream();
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, timeout.Token)).ToLowerInvariant();
            if (stream.CanSeek)
            {
                stream.Position = 0;
                await dav.PutAsync(library, id, blob, stream, file.Length, timeout.Token);
            }
            else
            {
                await using var reopened = file.OpenReadStream();
                await dav.PutAsync(library, id, blob, reopened, file.Length, timeout.Token);
            }
            return new(blob, file.FileName, file.Length, hash);
        }
        catch (Exception ex) when (IsUnavailable(ex, ct))
        {
            throw new InternalDocumentException("No se pudo guardar el archivo en la biblioteca de Nextcloud.", ex);
        }
    }

    internal async Task<MemoryStream> ReadVerifiedAsync(InternalDocumentLibrary library, InternalDocumentRevision revision, CancellationToken ct)
    {
        if (revision.FileBytes is <= 0 or > MaxBytes)
            throw new InternalDocumentException("El tamaño registrado del archivo es inválido.");
        var verified = new MemoryStream((int)revision.FileBytes);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            using var remote = await dav.OpenAsync(library, revision.DocumentId, revision.BlobId, timeout.Token);
            if (remote is null)
                throw new InternalDocumentException("El archivo de esta revisión no está disponible en Nextcloud.");

            await using var source = await remote.Content.ReadAsStreamAsync(timeout.Token);
            var buffer = new byte[81920];
            while (true)
            {
                var read = await source.ReadAsync(buffer, timeout.Token);
                if (read == 0) break;
                if (verified.Length + read > revision.FileBytes)
                    throw new InternalDocumentException("El archivo cambió en Nextcloud. Revisa su integridad.");
                await verified.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
            }
            if (verified.Length != revision.FileBytes ||
                !Convert.ToHexString(SHA256.HashData(verified.GetBuffer().AsSpan(0, (int)verified.Length)))
                    .Equals(revision.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InternalDocumentException("El archivo cambió en Nextcloud. Revisa su integridad.");

            verified.Position = 0;
            return verified;
        }
        catch (Exception ex)
        {
            await verified.DisposeAsync();
            if (!IsUnavailable(ex, ct)) throw;
            throw new InternalDocumentException("No se pudo comprobar la revisión en Nextcloud.", ex);
        }
    }

    private static bool IsUnavailable(Exception ex, CancellationToken ct) => !ct.IsCancellationRequested
        && ex is HttpRequestException or XmlException or InvalidOperationException or IOException or OperationCanceledException;
}

public sealed class InternalDocumentException(string message, Exception? inner = null) : Exception(message, inner);
