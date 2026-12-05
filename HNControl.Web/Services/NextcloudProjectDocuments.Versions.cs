using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Xml.Linq;

namespace HNControl.Web.Services;

public sealed partial class NextcloudProjectDocuments
{
    private static readonly XNamespace OwnCloud = "http://owncloud.org/ns";
    private static readonly XNamespace Nextcloud = "http://nextcloud.org/ns";
    private const int MaxVersions = 100;
    private const string FileProperties = """
        <d:propfind xmlns:d="DAV:" xmlns:oc="http://owncloud.org/ns"><d:prop><d:resourcetype/><oc:fileid/><d:getetag/><d:getcontentlength/><d:getlastmodified/></d:prop></d:propfind>
        """;
    private const string VersionProperties = """
        <d:propfind xmlns:d="DAV:" xmlns:nc="http://nextcloud.org/ns"><d:prop><d:getcontentlength/><d:getlastmodified/><nc:version-label/></d:prop></d:propfind>
        """;

    public sealed record FileRevision(string FileId, string? ETag, long? SizeBytes, DateTimeOffset? ModifiedAt);
    public sealed record FileVersion(string Id, string Label, long? SizeBytes, DateTimeOffset ModifiedAt);
    public sealed record VersionListing(FileRevision Current, IReadOnlyList<FileVersion> Previous, bool Truncated);

    public async Task<VersionListing?> ListVersionsAsync(Guid projectId, string? folder, string name, CancellationToken ct)
    {
        RequireName(name);
        var connection = Connection();
        var file = Target(connection, ProjectSegments(connection, projectId, FolderSegments(folder), name), collection: false);
        using var client = NewClient();
        var current = await ReadFileRevisionAsync(client, connection, file, ct);
        if (current is null) return null;

        var target = VersionTarget(connection, current.FileId, null);
        using var response = await SendAsync(client, connection, PropFind, target, ct, depth: 1, properties: VersionProperties);
        if (response.StatusCode == HttpStatusCode.NotFound) return new(current, [], false);
        var document = await ReadMultiStatusAsync(response, ct);
        var prefix = PathSegments(target);
        var versions = new List<FileVersion>();
        foreach (var resource in document.Root!.Elements(Dav + "response"))
        {
            if (!Uri.TryCreate(target, resource.Element(Dav + "href")?.Value, out var link)) continue;
            var path = PathSegments(link);
            if (path.Length != prefix.Length + 1 || !path.Take(prefix.Length).SequenceEqual(prefix, StringComparer.Ordinal)
                || !TryVersionTime(path[^1], out var time)) continue;
            var props = PropertiesIn(resource);
            if (props is null) continue;
            var label = LevantamientoSurveyService.Clip(props.Element(Nextcloud + "version-label")?.Value, 160);
            versions.Add(new(path[^1], label, FileSize(props), time));
        }
        var latest = versions.DistinctBy(x => x.Id).OrderByDescending(x => x.ModifiedAt).Take(MaxVersions + 1).ToArray();
        return new(current, latest.Take(MaxVersions).ToArray(), latest.Length > MaxVersions);
    }

    public async Task<HttpResponseMessage?> OpenVersionDownloadAsync(Guid projectId, string? folder, string name, string version, CancellationToken ct)
    {
        RequireName(name);
        RequireVersion(version);
        var connection = Connection();
        var file = Target(connection, ProjectSegments(connection, projectId, FolderSegments(folder), name), collection: false);
        using var client = NewClient();
        var current = await ReadFileRevisionAsync(client, connection, file, ct);
        return current is null ? null : await OpenFileAsync(client, connection, VersionTarget(connection, current.FileId, version), ct);
    }

    public async Task UploadVersionAsync(Guid projectId, string? folder, string name, string etag, Stream content, long length, CancellationToken ct)
    {
        RequireName(name);
        if (length is <= 0 or > MaxUploadBytes) throw new ArgumentException("Selecciona un archivo de hasta 25 MB que no esté vacío.");
        var expected = RequireETag(etag);
        var connection = Connection();
        var file = Target(connection, ProjectSegments(connection, projectId, FolderSegments(folder), name), collection: false);
        using var client = NewClient();
        await EnsureSameFileAsync(client, connection, file, expected, ct);
        await WriteVersionAsync(client, connection, file, expected, content, length, ct);
    }

    public async Task RestoreVersionAsync(Guid projectId, string? folder, string name, string version, string etag, CancellationToken ct)
    {
        RequireName(name);
        RequireVersion(version);
        var expected = RequireETag(etag);
        var connection = Connection();
        var file = Target(connection, ProjectSegments(connection, projectId, FolderSegments(folder), name), collection: false);
        using var client = NewClient();
        var current = await EnsureSameFileAsync(client, connection, file, expected, ct);
        using var historical = await OpenFileAsync(client, connection, VersionTarget(connection, current.FileId, version), ct)
            ?? throw new InvalidOperationException("Nextcloud ya no conserva esa versión del archivo.");
        if (historical.Content.Headers.ContentLength is not (>= 0 and <= MaxUploadBytes))
            throw new InvalidOperationException("No se pudo verificar un tamaño de hasta 25 MB para restaurar esta versión.");
        await using var content = await historical.Content.ReadAsStreamAsync(ct);
        await WriteVersionAsync(client, connection, file, expected, content, historical.Content.Headers.ContentLength.Value, ct);
    }

    private static async Task<FileRevision?> ReadFileRevisionAsync(HttpClient client, ConnectionSettings connection, Uri file, CancellationToken ct)
    {
        using var response = await SendAsync(client, connection, PropFind, file, ct, depth: 0, properties: FileProperties);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        var document = await ReadMultiStatusAsync(response, ct);
        var path = PathSegments(file);
        var resource = document.Root!.Elements(Dav + "response").FirstOrDefault(x =>
            Uri.TryCreate(file, x.Element(Dav + "href")?.Value, out var link) && PathSegments(link).SequenceEqual(path, StringComparer.Ordinal));
        var props = resource is null ? null : PropertiesIn(resource);
        if (props is null || props.Element(Dav + "resourcetype")?.Element(Dav + "collection") is not null) return null;
        var fileId = props.Element(OwnCloud + "fileid")?.Value.Trim();
        if (fileId is not { Length: > 0 and <= 20 } || !fileId.All(char.IsAsciiDigit))
            throw new InvalidOperationException("Nextcloud no confirmó el identificador del archivo.");
        var modified = DateTimeOffset.TryParse(props.Element(Dav + "getlastmodified")?.Value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var stamp) ? stamp : (DateTimeOffset?)null;
        var tag = ParseETag(props.Element(Dav + "getetag")?.Value);
        return new(fileId, tag?.ToString(), FileSize(props), modified);
    }

    private static async Task<FileRevision> EnsureSameFileAsync(HttpClient client, ConnectionSettings connection, Uri file,
        EntityTagHeaderValue expected, CancellationToken ct)
    {
        var current = await ReadFileRevisionAsync(client, connection, file, ct);
        if (current?.ETag != expected.ToString())
            throw new InvalidOperationException("El archivo cambió en Nextcloud. Actualiza el historial y vuelve a revisar la versión vigente.");
        return current;
    }

    private static async Task WriteVersionAsync(HttpClient client, ConnectionSettings connection, Uri file, EntityTagHeaderValue expected,
        Stream content, long length, CancellationToken ct)
    {
        using var body = new StreamContent(content);
        body.Headers.ContentLength = length;
        body.Headers.ContentType = new("application/octet-stream");
        using var response = await SendAsync(client, connection, HttpMethod.Put, file, ct, body, expectedTag: expected);
        if (response.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict or HttpStatusCode.NotFound)
            throw new InvalidOperationException("El archivo cambió en Nextcloud. Actualiza el historial y vuelve a revisar la versión vigente.");
        response.EnsureSuccessStatusCode();
    }

    private static Uri VersionTarget(ConnectionSettings connection, string fileId, string? version)
    {
        string[] parts = ["remote.php", "dav", "versions", connection.UserName, "versions", fileId];
        return Target(connection, version is null ? parts : parts.Append(version), collection: version is null);
    }

    private static long? FileSize(XElement props) => long.TryParse(props.Element(Dav + "getcontentlength")?.Value,
        NumberStyles.None, CultureInfo.InvariantCulture, out var length) ? length : null;

    private static bool TryVersionTime(string? version, out DateTimeOffset date)
    {
        if (version is { Length: > 0 and <= 12 } && long.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var timestamp)
            && timestamp > 0 && timestamp <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            date = DateTimeOffset.FromUnixTimeSeconds(timestamp);
            return true;
        }
        date = default;
        return false;
    }

    private static void RequireVersion(string? value)
    {
        if (!TryVersionTime(value, out _)) throw new ArgumentException("La versión del documento no es válida.");
    }

    private static EntityTagHeaderValue? ParseETag(string? value) => value is { Length: > 0 and <= 128 }
        && EntityTagHeaderValue.TryParse(value, out var tag) && !tag.IsWeak && tag.Tag != "*" ? tag : null;

    private static EntityTagHeaderValue RequireETag(string? value) => ParseETag(value)
        ?? throw new ArgumentException("Actualiza el historial para confirmar la versión vigente.");
}
