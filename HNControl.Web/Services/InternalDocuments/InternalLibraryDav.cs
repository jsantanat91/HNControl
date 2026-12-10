using System.Net;
using HNControl.Web.Models;

namespace HNControl.Web.Services;

public sealed partial class NextcloudProjectDocuments
{
    // Use the proven DAV request and connection code with a different account and fixed namespace.
    internal sealed class InternalLibraryDav(IHttpClientFactory clients, IConfiguration configuration)
    {
        private const string Section = "InternalDocuments:Nextcloud";
        public bool IsConfigured => Settings() is not null;

        public async Task PutAsync(InternalDocumentLibrary library, Guid documentId, Guid blobId, Stream stream,
            long length, CancellationToken ct)
        {
            var settings = RequireSettings();
            var segments = FileSegments(settings, library, documentId, blobId);
            using var client = Client();
            for (var depth = 5; depth < segments.Length; depth++)
            {
                var folder = Target(settings, segments.Take(depth), collection: true);
                if (await CollectionExistsAsync(client, settings, folder, ct)) continue;
                using var create = await SendAsync(client, settings, MkCol, folder, ct);
                if (create.StatusCode == HttpStatusCode.MethodNotAllowed &&
                    await CollectionExistsAsync(client, settings, folder, ct)) continue;
                create.EnsureSuccessStatusCode();
            }
            using var body = new StreamContent(stream);
            body.Headers.ContentType = new("application/octet-stream");
            body.Headers.ContentLength = length;
            var target = Target(settings, segments, collection: false);
            using var result = await SendAsync(client, settings, HttpMethod.Put, target, ct, body, onlyIfMissing: true);
            result.EnsureSuccessStatusCode();
        }

        public async Task<HttpResponseMessage?> OpenAsync(InternalDocumentLibrary library, Guid documentId, Guid blobId,
            CancellationToken ct)
        {
            var settings = RequireSettings();
            using var client = Client();
            var target = Target(settings, FileSegments(settings, library, documentId, blobId), collection: false);
            return await OpenFileAsync(client, settings, target, ct);
        }

        private HttpClient Client()
        {
            var client = clients.CreateClient(ClientName);
            client.Timeout = TimeSpan.FromSeconds(60);
            return client;
        }

        private ConnectionSettings RequireSettings() => Settings()
            ?? throw new InvalidOperationException("Configura una cuenta de Nextcloud exclusiva para la biblioteca.");

        private ConnectionSettings? Settings()
        {
            var settings = ReadConnection(configuration, Section);
            if (settings is null || string.Equals(settings.UserName, "hn_control_files", StringComparison.OrdinalIgnoreCase)
                || string.Equals(settings.UserName, configuration["Projects:Nextcloud:UserName"]?.Trim(), StringComparison.OrdinalIgnoreCase)
                || string.Equals(configuration[$"{Section}:AppPassword"]?.Trim(),
                    configuration["Projects:Nextcloud:AppPassword"]?.Trim(), StringComparison.Ordinal))
                return null;
            return settings;
        }

        private static string[] FileSegments(ConnectionSettings settings, InternalDocumentLibrary library, Guid documentId, Guid blobId)
        {
            if (!Enum.IsDefined(library) || documentId == Guid.Empty || blobId == Guid.Empty)
                throw new ArgumentException("Referencia de documento inválida.");
            return ["remote.php", "dav", "files", settings.UserName, "HNControl", "InternalLibrary",
                library.ToString().ToLowerInvariant(), documentId.ToString("N"), blobId.ToString("N"), "original"];
        }
    }
}
