using System.Net;

namespace HNControl.Web.Services;

public sealed partial class NextcloudProjectDocuments
{
    internal sealed class EmployeeRecordDav(IHttpClientFactory clients, IConfiguration configuration)
    {
        private const string Section = "EmployeeRecords:Nextcloud";
        public bool IsConfigured => Settings() is not null;

        public async Task PutAsync(Guid recordId, Guid blobId, Stream contents, long bytes, CancellationToken ct)
        {
            var settings = RequireSettings();
            var path = RecordSegments(settings, recordId, blobId);
            using var client = Client();
            for (var depth = 5; depth < path.Length; depth++)
            {
                var folder = Target(settings, path.Take(depth), collection: true);
                if (await CollectionExistsAsync(client, settings, folder, ct)) continue;
                using var created = await SendAsync(client, settings, MkCol, folder, ct);
                if (created.StatusCode == HttpStatusCode.MethodNotAllowed &&
                    await CollectionExistsAsync(client, settings, folder, ct)) continue;
                created.EnsureSuccessStatusCode();
            }
            using var body = new StreamContent(contents);
            body.Headers.ContentType = new("application/octet-stream");
            body.Headers.ContentLength = bytes;
            using var result = await SendAsync(client, settings, HttpMethod.Put,
                Target(settings, path, collection: false), ct, body, onlyIfMissing: true);
            result.EnsureSuccessStatusCode();
        }

        public async Task<HttpResponseMessage?> OpenAsync(Guid recordId, Guid blobId, CancellationToken ct)
        {
            var settings = RequireSettings();
            using var client = Client();
            var target = Target(settings, RecordSegments(settings, recordId, blobId), collection: false);
            return await OpenFileAsync(client, settings, target, ct);
        }

        public async Task DeleteUncommittedAsync(Guid recordId, Guid blobId, CancellationToken ct)
        {
            var settings = RequireSettings();
            using var client = Client();
            // Remove only the exact blob created for a confirmed rollback, never a parent collection.
            var target = Target(settings, RecordSegments(settings, recordId, blobId), collection: false);
            using var response = await SendAsync(client, settings, HttpMethod.Delete, target, ct);
            if (response.StatusCode != HttpStatusCode.NotFound) response.EnsureSuccessStatusCode();
        }

        private HttpClient Client()
        {
            var client = clients.CreateClient(ClientName);
            client.Timeout = TimeSpan.FromSeconds(60);
            return client;
        }

        private ConnectionSettings RequireSettings() => Settings()
            ?? throw new InvalidOperationException("El expediente laboral necesita una cuenta dedicada de Nextcloud.");

        private ConnectionSettings? Settings()
        {
            var settings = ReadConnection(configuration, Section);
            if (settings is null || IsSameUser(settings.UserName, "hn_control_files") ||
                IsSameUser(settings.UserName, "hn_control_library") || SharesCredentials(settings, "Projects:Nextcloud") ||
                SharesCredentials(settings, "InternalDocuments:Nextcloud"))
                return null;
            return settings;
        }

        private bool SharesCredentials(ConnectionSettings settings, string section) =>
            IsSameUser(settings.UserName, configuration[$"{section}:UserName"]?.Trim()) ||
            string.Equals(configuration[$"{Section}:AppPassword"]?.Trim(), configuration[$"{section}:AppPassword"]?.Trim(),
                StringComparison.Ordinal);

        private static bool IsSameUser(string user, string? other) => string.Equals(user, other, StringComparison.OrdinalIgnoreCase);

        private static string[] RecordSegments(ConnectionSettings settings, Guid recordId, Guid blobId)
        {
            if (recordId == Guid.Empty || blobId == Guid.Empty)
                throw new ArgumentException("La referencia del archivo del expediente no es válida.");
            return ["remote.php", "dav", "files", settings.UserName, "HNControl", "EmployeeRecords",
                recordId.ToString("N"), blobId.ToString("N"), "original"];
        }
    }
}
