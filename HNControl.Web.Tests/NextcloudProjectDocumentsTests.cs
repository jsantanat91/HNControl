using System.Net;
using System.Security.Claims;
using System.Text;
using System.Xml.Linq;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Pages.Projects;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

internal static class NextcloudProjectDocumentsTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Projects:Nextcloud:BaseUrl"] = "https://files.example.test",
            ["Projects:Nextcloud:UserName"] = "project-service",
            ["Projects:Nextcloud:AppPassword"] = "fixture-credential"
        }).Build();
        var dav = new WebDavFixture();
        var documents = new NextcloudProjectDocuments(new WebDavFactory(dav), config);
        var ownerId = Guid.NewGuid();
        var laterId = Guid.NewGuid();
        var ct = CancellationToken.None;
        var expectedPrefix = $"/remote.php/dav/files/project-service/HNControl/Projects/{ownerId:N}";
        var missing = await documents.ListAsync(ownerId, null, ct);
        check(!missing.Exists && dav.Requests.Single().Method == "PROPFIND" && dav.Requests.Single().Depth == "1", "Nextcloud: una consulta a la raíz inexistente no escribe nada");
        await documents.CreateFolderAsync(ownerId, null, "Planificación y acta", ct);
        check(dav.Folders.Contains(expectedPrefix + "/Planificación y acta") && dav.Requests.Where(x => x.Method == "MKCOL").Count() == 4,
            "Nextcloud: las carpetas nuevas quedan bajo el ProjectId y se crean los padres fijos");
        using var original = new MemoryStream("original"u8.ToArray());
        await documents.UploadAsync(ownerId, "Planificación y acta", "Diseño 1.pdf", original, original.Length, ct);
        var uploaded = dav.Requests.Last();
        check(uploaded.Precondition == "*" && uploaded.Uri.AbsolutePath == expectedPrefix + "/Planificaci%C3%B3n%20y%20acta/Dise%C3%B1o%201.pdf"
            && uploaded.Authorization == "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("project-service:fixture-credential")),
            "Nextcloud: el archivo se codifica por segmento y se sube con condición de no sobrescribir");
        try
        {
            using var replacement = new MemoryStream("replacement"u8.ToArray());
            await documents.UploadAsync(ownerId, "Planificación y acta", "Diseño 1.pdf", replacement, replacement.Length, ct);
            check(false, "No se permite reemplazar un documento");
        }
        catch (InvalidOperationException) { check(dav.Files[expectedPrefix + "/Planificación y acta/Diseño 1.pdf"].SequenceEqual("original"u8.ToArray()), "Nextcloud: un nombre duplicado no sobrescribe el original"); }
        var listing = await documents.ListAsync(ownerId, "Planificación y acta", ct);
        check(listing.Exists && listing.Entries.Single().Name == "Diseño 1.pdf" && listing.Entries.Single().SizeBytes == 8,
            "Nextcloud: interpreta propiedades WebDAV y sólo muestra hijos directos dentro del proyecto");
        using (var downloaded = await documents.OpenDownloadAsync(ownerId, "Planificación y acta", "Diseño 1.pdf", ct))
            check(downloaded != null && await downloaded.Content.ReadAsStringAsync(ct) == "original", "Nextcloud: el archivo se descarga desde la cuenta de servicio");
        using (var foreign = await documents.OpenDownloadAsync(laterId, "Planificación y acta", "Diseño 1.pdf", ct))
            check(foreign == null, "Nextcloud: otro proyecto no hereda documentos con la misma ruta relativa");
        var file = "Diseño 1.pdf";
        var folder = "Planificación y acta";
        var initial = (await documents.ListVersionsAsync(ownerId, folder, file, ct))!;
        check(initial.Current.ETag is not null && initial.Previous.Count == 0, "Nextcloud: historial identifica el archivo y su revisión actual");
        using (var update = new MemoryStream("actualizado"u8.ToArray()))
            await documents.UploadVersionAsync(ownerId, folder, file, initial.Current.ETag!, update, update.Length, ct);
        var history = (await documents.ListVersionsAsync(ownerId, folder, file, ct))!;
        var previous = history.Previous.Single();
        using (var old = await documents.OpenVersionDownloadAsync(ownerId, folder, file, previous.Id, ct))
            check(await old!.Content.ReadAsStringAsync(ct) == "original" && history.Current.ETag != initial.Current.ETag
                && dav.Requests.Any(x => x.IfMatch == initial.Current.ETag), "Nextcloud: una revisión conserva el original y escribe con ETag");
        var priorPuts = dav.Requests.Count(x => x.Method == "PUT");
        using (var stale = new MemoryStream("obsoleto"u8.ToArray()))
        {
            try { await documents.UploadVersionAsync(ownerId, folder, file, initial.Current.ETag!, stale, stale.Length, ct); check(false, "Debe rechazar una revisión obsoleta"); }
            catch (InvalidOperationException) { check(dav.Requests.Count(x => x.Method == "PUT") == priorPuts, "Nextcloud: un ETag obsoleto evita sustituir el archivo vigente"); }
        }
        await documents.RestoreVersionAsync(ownerId, folder, file, previous.Id, history.Current.ETag!, ct);
        using (var restored = await documents.OpenDownloadAsync(ownerId, folder, file, ct))
            check(await restored!.Content.ReadAsStringAsync(ct) == "original" && dav.Requests.Any(x => x.IfMatch == history.Current.ETag)
                && (await documents.ListVersionsAsync(ownerId, folder, file, ct))!.Previous.Count == 2,
                "Nextcloud: recuperación deja el historial y archiva también la versión sustituida");
        priorPuts = dav.Requests.Count(x => x.Method == "PUT");
        try { await documents.RestoreVersionAsync(laterId, folder, file, previous.Id, history.Current.ETag!, ct); check(false, "No debe restaurar en otro expediente"); }
        catch (InvalidOperationException) { check(dav.Requests.Count(x => x.Method == "PUT") == priorPuts, "Nextcloud: un ID histórico jamás permite saltar entre expedientes"); }
        await documents.PrepareProjectFolderAsync(laterId, ct);
        var writes = dav.Requests.Count(x => x.Method == "MKCOL");
        await documents.PrepareProjectFolderAsync(laterId, ct);
        check((await documents.ListAsync(laterId, null, ct)).Exists && writes == dav.Requests.Count(x => x.Method == "MKCOL"),
            "Nextcloud: el alta prepara la carpeta raíz y el reintento vuelve a abrir la misma");
        var before = dav.Requests.Count;
        try { await documents.OpenDownloadAsync(ownerId, "../proyecto", "Diseño 1.pdf", ct); check(false, "Ruta inválida debe rechazarse"); }
        catch (ArgumentException) { check(dav.Requests.Count == before && !NextcloudProjectDocuments.IsSafeName("acta%2fprueba.pdf"), "Nextcloud: no envía nombres o rutas que escapen la carpeta") ; }

        config["Projects:Nextcloud:ApiBaseUrl"] = "http://nextcloud.example.test:80";
        check(!documents.IsConfigured, "Nextcloud: rechaza HTTP fuera del alias privado permitido");
        config["Projects:Nextcloud:ApiBaseUrl"] = "http://hn-project-tools-nextcloud:80";
        await documents.ListAsync(ownerId, null, ct);
        var local = dav.Requests.Last();
        check(local.Uri.Host == "hn-project-tools-nextcloud" && local.Uri.Port == 80 && local.Host == "files.example.test" && local.Proto == "https",
            "Nextcloud: conserva la autoridad HTTPS canónica al usar el alias Docker");

        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        var project = new Project { Id = ownerId, Client = new Client { Name = "Cliente demo" }, Title = "Proyecto demo",
            AssignedUserId = "owner", AssignedEmployee = new EmployeeProfile { UserId = "owner", FullName = "Ejemplo" } };
        db.Projects.Add(project);
        await db.SaveChangesAsync(ct);
        DocumentsModel NewPage(string role, string user)
        {
            var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim(ClaimTypes.NameIdentifier, user), new Claim(ClaimTypes.Role, role)], "test")) };
            return new DocumentsModel(db, new DeniedActions(), documents, Microsoft.Extensions.Logging.Abstractions.NullLogger<DocumentsModel>.Instance)
            {
                PageContext = new PageContext { HttpContext = http },
                TempData = new TempDataDictionary(http, new ClientCommunicationTests.MemoryTempData())
            };
        }
        before = dav.Requests.Count;
        var denied = NewPage(AppRoles.Employee, "other");
        check(await denied.OnGetAsync(ownerId, null, ct) is ForbidResult
            && await denied.OnGetDownloadAsync(ownerId, "Planificación y acta", "Diseño 1.pdf", ct) is ForbidResult
            && await denied.OnGetDownloadAsync(ownerId, folder, file, ct, previous.Id) is ForbidResult
            && dav.Requests.Count == before, "Nextcloud: un empleado ajeno no lee el expediente ni abre archivos por URL directa");
        var owner = NewPage(AppRoles.Employee, "owner");
        check(await owner.OnGetAsync(ownerId, null, ct) is PageResult && !owner.CanWrite
            && await owner.OnPostCreateFolderAsync(ownerId, null, "Prueba", ct) is ForbidResult,
            "Nextcloud: la persona responsable puede consultar, con acciones de escritura reservadas al rol autorizado");
        var admin = NewPage(AppRoles.Admin, "manager");
        await admin.OnPostCreateFolderAsync(ownerId, null, "Contratos", ct);
        check(await db.Set<ProjectWorkspaceEvent>().AnyAsync(x => x.ProjectId == ownerId && x.Action.Contains("Contratos"), ct),
            "Nextcloud: las operaciones de escritura desde Control quedan en el historial del proyecto");
        project.Status = ProjectStatus.Closed;
        await db.SaveChangesAsync(ct);
        before = dav.Requests.Count;
        check(await admin.OnPostCreateFolderAsync(ownerId, null, "Prueba", ct) is ForbidResult && dav.Requests.Count == before,
            "Nextcloud: el proyecto cerrado conserva sus documentos en modo consulta");
        check(await admin.OnPostRestoreVersionAsync(ownerId, folder, file, previous.Id, history.Current.ETag, true, ct) is ForbidResult
            && dav.Requests.Count == before, "Nextcloud: en un proyecto cerrado no se recuperan versiones sobre el archivo vigente");
    }

    private sealed class DeniedActions : IActionAccessService
    {
        public Task<bool> HasActionAsync(ClaimsPrincipal user, string actionKey) => Task.FromResult(false);
        public Task<HashSet<string>> GetAllowedActionsAsync(ClaimsPrincipal user) => Task.FromResult(new HashSet<string>());
    }

    private sealed class WebDavFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class WebDavFixture : HttpMessageHandler
    {
        public HashSet<string> Folders { get; } = ["/remote.php/dav/files/project-service"];
        public Dictionary<string, byte[]> Files { get; } = new();
        private readonly Dictionary<string, (string FileId, string ETag)> metadata = new();
        private readonly Dictionary<string, byte[]> versions = new();
        private int nextId = 100;
        private long nextVersion = 1760000000;
        public List<Observed> Requests { get; } = new();
        public sealed record Observed(string Method, Uri Uri, string? Depth, string? Precondition, string? Authorization, string? Host, string? Proto, string? IfMatch);
        private static readonly XNamespace Dav = "DAV:";
        private static readonly XNamespace OwnCloud = "http://owncloud.org/ns";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? Header(string name) => request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;
            var uri = request.RequestUri!;
            var path = Uri.UnescapeDataString(uri.AbsolutePath).TrimEnd('/');
            var method = request.Method.Method;
            Requests.Add(new(method, uri, Header("Depth"), Header("If-None-Match"), request.Headers.Authorization?.ToString(), request.Headers.Host, Header("X-Forwarded-Proto"), Header("If-Match")));
            if (method == "PROPFIND")
            {
                if (Files.TryGetValue(path, out var file)) return MultiStatus([Row(path, false, file.Length, metadata[path])]);
                if (path.StartsWith("/remote.php/dav/versions/project-service/versions/", StringComparison.Ordinal))
                    return MultiStatus(versions.Where(x => Parent(x.Key) == path).Select(x => Row(x.Key, false, x.Value.Length)));
                if (!Folders.Contains(path)) return new(HttpStatusCode.NotFound);
                var rows = new List<XElement> { Row(path, true) };
                if (Header("Depth") == "1")
                {
                    rows.AddRange(Folders.Where(x => Parent(x) == path).Select(x => Row(x, true)));
                    rows.AddRange(Files.Where(x => Parent(x.Key) == path).Select(x => Row(x.Key, false, x.Value.Length)));
                    rows.Add(Row("/remote.php/dav/files/project-service/other-project/externo.pdf", false, 17));
                    rows.Add(Row(path + "/carpeta/archivo-nieto.pdf", false, 11));
                }
                return MultiStatus(rows);
            }
            if (method == "GET") return Files.TryGetValue(path, out var stored) || versions.TryGetValue(path, out stored)
                ? new(HttpStatusCode.OK) { Content = new ByteArrayContent(stored) } : new(HttpStatusCode.NotFound);
            if (!Folders.Contains(Parent(path))) return new(HttpStatusCode.Conflict);
            if (method == "MKCOL") return Files.ContainsKey(path) || !Folders.Add(path) ? new(HttpStatusCode.MethodNotAllowed) : new(HttpStatusCode.Created);
            if (Files.ContainsKey(path) && Header("If-None-Match") == "*" || Folders.Contains(path)) return new(HttpStatusCode.PreconditionFailed);
            if (Header("If-Match") is { } etag && (!metadata.TryGetValue(path, out var existing) || existing.ETag != etag))
                return new(HttpStatusCode.PreconditionFailed);
            if (Files.TryGetValue(path, out var original))
                versions[$"/remote.php/dav/versions/project-service/versions/{metadata[path].FileId}/{nextVersion++}"] = original;
            var id = metadata.TryGetValue(path, out var identity) ? identity.FileId : (++nextId).ToString();
            metadata[path] = (id, $"\"rev-{nextVersion}\"");
            Files[path] = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            return new(HttpStatusCode.Created);
        }

        private static HttpResponseMessage MultiStatus(IEnumerable<XElement> rows) => new(HttpStatusCode.MultiStatus)
        {
            Content = new StringContent(new XElement(Dav + "multistatus", rows).ToString())
        };

        private static string Parent(string path) => path[..path.LastIndexOf('/')];

        private static XElement Row(string path, bool folder, long size = 0, (string FileId, string ETag)? file = null) => new(Dav + "response",
            new XElement(Dav + "href", string.Join('/', path.Split('/').Select(Uri.EscapeDataString)) + (folder ? "/" : "")),
            new XElement(Dav + "propstat", new XElement(Dav + "status", "HTTP/1.1 200 OK"),
                new XElement(Dav + "prop", new XElement(Dav + "resourcetype", folder ? new XElement(Dav + "collection") : null),
                    new XElement(Dav + "getlastmodified", "Fri, 04 Dec 2026 14:00:00 GMT"), new XElement(Dav + "getcontentlength", size),
                    file is { } item ? new XElement(OwnCloud + "fileid", item.FileId) : null,
                    file is { } revision ? new XElement(Dav + "getetag", revision.ETag) : null)));
    }
}
