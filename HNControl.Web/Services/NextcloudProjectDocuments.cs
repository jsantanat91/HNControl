using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace HNControl.Web.Services;

/// <summary>WebDAV access to project folders owned by the dedicated Nextcloud integration user.</summary>
public sealed partial class NextcloudProjectDocuments(IHttpClientFactory clients, IConfiguration configuration)
{
    public const string ClientName = "nextcloud-project-documents";
    public const int MaxUploadBytes = 25 * 1024 * 1024;
    private const string LocalNextcloud = "http://hn-project-tools-nextcloud:80";
    private const int MaxFolderDepth = 12;
    private const int MaxNameLength = 160;
    private const int MaxEntries = 500;
    private static readonly HttpMethod PropFind = new("PROPFIND");
    private static readonly HttpMethod MkCol = new("MKCOL");
    private static readonly XNamespace Dav = "DAV:";
    private const string Properties = """
        <d:propfind xmlns:d="DAV:"><d:prop><d:resourcetype/><d:getcontentlength/><d:getlastmodified/></d:prop></d:propfind>
        """;

    public bool IsConfigured => ReadConnection() is not null;

    public sealed record Entry(string Name, bool IsFolder, long? SizeBytes, DateTimeOffset? ModifiedAt);
    public sealed record Listing(bool Exists, IReadOnlyList<Entry> Entries, bool Truncated);

    public static bool IsSafeName(string? name) => name is { Length: > 0 and <= MaxNameLength }
        && !string.IsNullOrWhiteSpace(name) && name is not ("." or "..") && name == name.Trim()
        && !name.Any(c => char.IsControl(c) || c is '/' or '\\' or ':' or '#' or '%' or '?' or '"' or '<' or '>' or '|' or '*');

    public static string[] FolderSegments(string? folder)
    {
        if (string.IsNullOrEmpty(folder)) return [];
        if (folder.Length > 1024) throw new ArgumentException("La ruta de la carpeta es demasiado larga.");
        var parts = folder.Split('/');
        if (parts.Length > MaxFolderDepth || parts.Any(s => !IsSafeName(s)))
            throw new ArgumentException("La ruta de la carpeta no es válida.");
        return parts;
    }

    public async Task PrepareProjectFolderAsync(Guid projectId, CancellationToken ct)
    {
        var connection = Connection();
        using var client = NewClient();
        await EnsureProjectRootAsync(client, connection, projectId, ct);
    }

    public async Task<Listing> ListAsync(Guid projectId, string? folder, CancellationToken ct)
    {
        var connection = Connection();
        var segments = ProjectSegments(connection, projectId, FolderSegments(folder));
        var target = Target(connection, segments, collection: true);
        using var client = NewClient();
        using var response = await SendAsync(client, connection, PropFind, target, ct, depth: 1);
        if (response.StatusCode == HttpStatusCode.NotFound) return new(false, [], false);
        var xml = await ReadMultiStatusAsync(response, ct);
        var prefix = PathSegments(target);
        var entries = new List<Entry>();
        var isCollection = false;
        foreach (var resource in xml.Root!.Elements(Dav + "response"))
        {
            var props = PropertiesIn(resource);
            var href = resource.Element(Dav + "href")?.Value;
            if (props == null || !Uri.TryCreate(target, href, out var link)) continue;
            var path = PathSegments(link);
            if (path.Length < prefix.Length || !path.Take(prefix.Length).SequenceEqual(prefix, StringComparer.Ordinal)) continue;
            var isFolder = props.Element(Dav + "resourcetype")?.Element(Dav + "collection") != null;
            if (path.Length == prefix.Length) { isCollection = isFolder; continue; }
            // Only this folder's direct children are exposed. Requests are rebuilt from local segments.
            if (path.Length != prefix.Length + 1 || !IsSafeName(path[^1])) continue;
            var size = !isFolder && long.TryParse(props.Element(Dav + "getcontentlength")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var length)
                ? length : (long?)null;
            var date = DateTimeOffset.TryParse(props.Element(Dav + "getlastmodified")?.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var modified)
                ? modified : (DateTimeOffset?)null;
            entries.Add(new(path[^1], isFolder, size, date));
        }
        if (!isCollection) return new(false, [], false);
        var sorted = entries.DistinctBy(item => item.Name, StringComparer.Ordinal)
            .OrderByDescending(item => item.IsFolder).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(MaxEntries + 1).ToList();
        return new(true, sorted.Take(MaxEntries).ToList(), sorted.Count > MaxEntries);
    }

    public async Task CreateFolderAsync(Guid projectId, string? folder, string name, CancellationToken ct)
    {
        var path = FolderSegments(folder);
        RequireName(name);
        if (path.Length == MaxFolderDepth) throw new ArgumentException("Esta carpeta ya alcanzó el nivel máximo de subcarpetas.");
        _ = FolderSegments(string.Join('/', path.Append(name)));
        var connection = Connection();
        using var client = NewClient();
        if (path.Length == 0) await EnsureProjectRootAsync(client, connection, projectId, ct);
        var target = Target(connection, ProjectSegments(connection, projectId, path, name), collection: true);
        using var response = await SendAsync(client, connection, MkCol, target, ct);
        if (response.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.PreconditionFailed)
            throw new InvalidOperationException("Ya existe un archivo o una carpeta con ese nombre.");
        if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound)
            throw new InvalidOperationException("No se encontró la carpeta que debe contener esta subcarpeta.");
        response.EnsureSuccessStatusCode();
    }

    public async Task UploadAsync(Guid projectId, string? folder, string name, Stream content, long length, CancellationToken ct)
    {
        var path = FolderSegments(folder);
        RequireName(name);
        if (length is <= 0 or > MaxUploadBytes) throw new ArgumentException("Selecciona un archivo de hasta 25 MB que no esté vacío.");
        var connection = Connection();
        using var client = NewClient();
        if (path.Length == 0) await EnsureProjectRootAsync(client, connection, projectId, ct);
        var target = Target(connection, ProjectSegments(connection, projectId, path, name), collection: false);
        using var body = new StreamContent(content);
        body.Headers.ContentType = new("application/octet-stream");
        body.Headers.ContentLength = length;
        using var response = await SendAsync(client, connection, HttpMethod.Put, target, ct, body, onlyIfMissing: true);
        if (response.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.MethodNotAllowed)
            throw new InvalidOperationException("Ya existe un archivo o una carpeta con ese nombre. Cambia el nombre antes de subirlo.");
        if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound)
            throw new InvalidOperationException("No se encontró la carpeta de destino.");
        response.EnsureSuccessStatusCode();
    }

    public async Task<HttpResponseMessage?> OpenDownloadAsync(Guid projectId, string? folder, string name, CancellationToken ct)
    {
        RequireName(name);
        var connection = Connection();
        var target = Target(connection, ProjectSegments(connection, projectId, FolderSegments(folder), name), collection: false);
        using var client = NewClient();
        return await OpenFileAsync(client, connection, target, ct);
    }

    private static async Task<HttpResponseMessage?> OpenFileAsync(HttpClient client, ConnectionSettings connection, Uri target, CancellationToken ct)
    {
        var response = await SendAsync(client, connection, HttpMethod.Get, target, ct);
        if (response.StatusCode == HttpStatusCode.OK) return response;
        using (response)
        {
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed) return null;
            response.EnsureSuccessStatusCode();
            throw new HttpRequestException("Nextcloud no devolvió un archivo completo.");
        }
    }

    private HttpClient NewClient()
    {
        var client = clients.CreateClient(ClientName);
        client.Timeout = TimeSpan.FromSeconds(60);
        return client;
    }

    private static void RequireName(string? name)
    {
        if (!IsSafeName(name)) throw new ArgumentException("Usa un nombre de hasta 160 caracteres, sin diagonales ni caracteres reservados.");
    }

    private static string[] ProjectSegments(ConnectionSettings connection, Guid projectId, string[] folder, string? name = null)
    {
        if (projectId == Guid.Empty) throw new ArgumentException("Selecciona un proyecto válido.");
        var result = new List<string> { "remote.php", "dav", "files", connection.UserName, "HNControl", "Projects", projectId.ToString("N") };
        result.AddRange(folder);
        if (name != null) result.Add(name);
        return result.ToArray();
    }

    private static Uri Target(ConnectionSettings connection, IEnumerable<string> segments, bool collection) =>
        new(connection.Root, string.Join('/', segments.Select(Uri.EscapeDataString)) + (collection ? "/" : ""));

    private async Task EnsureProjectRootAsync(HttpClient client, ConnectionSettings connection, Guid projectId, CancellationToken ct)
    {
        var segments = ProjectSegments(connection, projectId, []);
        var root = Target(connection, segments, collection: true);
        if (await CollectionExistsAsync(client, connection, root, ct)) return;
        // Bootstrap only the known directory chain. Arbitrary user-supplied parents are never auto-created.
        for (var depth = 5; depth <= segments.Length; depth++)
        {
            var target = Target(connection, segments.Take(depth), collection: true);
            if (await CollectionExistsAsync(client, connection, target, ct)) continue;
            using var create = await SendAsync(client, connection, MkCol, target, ct);
            if (create.StatusCode == HttpStatusCode.MethodNotAllowed && await CollectionExistsAsync(client, connection, target, ct)) continue;
            create.EnsureSuccessStatusCode();
        }
    }

    private static async Task<bool> CollectionExistsAsync(HttpClient client, ConnectionSettings connection, Uri target, CancellationToken ct)
    {
        using var response = await SendAsync(client, connection, PropFind, target, ct, depth: 0);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        var document = await ReadMultiStatusAsync(response, ct);
        var collection = document.Root!.Elements(Dav + "response").Any(resource =>
            Uri.TryCreate(target, resource.Element(Dav + "href")?.Value, out var link)
            && PathSegments(link).SequenceEqual(PathSegments(target), StringComparer.Ordinal)
            && PropertiesIn(resource)?.Element(Dav + "resourcetype")?.Element(Dav + "collection") != null);
        if (!collection) throw new InvalidOperationException("La carpeta del proyecto en Nextcloud no es válida.");
        return true;
    }

    private static async Task<XDocument> ReadMultiStatusAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode != HttpStatusCode.MultiStatus)
        {
            response.EnsureSuccessStatusCode();
            throw new HttpRequestException("Nextcloud no devolvió una respuesta WebDAV de propiedades.");
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var stopRead = timeout.Token.Register(() => stream.Dispose());
        var settings = new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024 };
        using var reader = XmlReader.Create(stream, settings);
        var xml = await XDocument.LoadAsync(reader, LoadOptions.None, timeout.Token);
        if (xml.Root?.Name != Dav + "multistatus") throw new XmlException("La raíz de la respuesta no es WebDAV.");
        return xml;
    }

    private static XElement? PropertiesIn(XElement resource) => resource.Elements(Dav + "propstat")
        .FirstOrDefault(x => (x.Element(Dav + "status")?.Value ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1) == "200")
        ?.Element(Dav + "prop");

    private static string[] PathSegments(Uri uri) => uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
        .Select(Uri.UnescapeDataString).ToArray();

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, ConnectionSettings connection, HttpMethod method,
        Uri target, CancellationToken ct, HttpContent? body = null, int? depth = null, bool onlyIfMissing = false,
        string? properties = null, EntityTagHeaderValue? expectedTag = null)
    {
        using var request = new HttpRequestMessage(method, target);
        request.Headers.Authorization = connection.Authorization;
        if (connection.CanonicalHost is { } host)
        {
            request.Headers.Host = host;
            request.Headers.Add("X-Forwarded-Host", host);
            request.Headers.Add("X-Forwarded-Proto", "https");
        }
        if (depth.HasValue)
        {
            request.Headers.Add("Depth", depth.Value.ToString(CultureInfo.InvariantCulture));
            request.Content = new StringContent(properties ?? Properties, Encoding.UTF8, "application/xml");
        }
        else request.Content = body;
        if (onlyIfMissing) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        if (expectedTag is not null) request.Headers.IfMatch.Add(expectedTag);
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private sealed record ConnectionSettings(Uri Root, string UserName, AuthenticationHeaderValue Authorization, string? CanonicalHost);

    private ConnectionSettings Connection() => ReadConnection()
        ?? throw new InvalidOperationException("Nextcloud todavía no está configurado para este expediente.");

    private ConnectionSettings? ReadConnection() => ReadConnection(configuration, "Projects:Nextcloud");

    private static ConnectionSettings? ReadConnection(IConfiguration configuration, string section)
    {
        var canonical = HttpsRoot(configuration[$"{section}:BaseUrl"]);
        var api = configuration[$"{section}:ApiBaseUrl"]?.Trim().TrimEnd('/');
        var isDocker = string.Equals(api, LocalNextcloud, StringComparison.OrdinalIgnoreCase);
        var root = isDocker ? new Uri(LocalNextcloud + "/") : string.IsNullOrEmpty(api) ? canonical : HttpsRoot(api);
        var user = configuration[$"{section}:UserName"]?.Trim();
        var password = configuration[$"{section}:AppPassword"]?.Trim();
        if (root is null || !IsSafeName(user) || string.IsNullOrEmpty(password) || password.Any(char.IsControl)
            || isDocker && canonical is not { AbsolutePath: "/" }) return null;
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}"));
        return new(root, user!, new("Basic", encoded), isDocker ? canonical!.Authority : null);
    }

    private static Uri? HttpsRoot(string? setting) =>
        Uri.TryCreate(setting?.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var root) && root.Scheme == Uri.UriSchemeHttps
        && root.Host.Length > 0 && root.UserInfo.Length == 0 && root.Query.Length == 0 && root.Fragment.Length == 0 ? root : null;
}
