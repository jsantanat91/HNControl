using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using HNControl.Web.Services;
using HNControl.Web.Services.EmployeeRecords;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

internal static class EmployeeRecordStorageTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var ct = CancellationToken.None;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EmployeeRecords:Nextcloud:BaseUrl"] = "https://cloud.example.test",
            ["EmployeeRecords:Nextcloud:ApiBaseUrl"] = "http://hn-project-tools-nextcloud:80",
            ["EmployeeRecords:Nextcloud:UserName"] = "hn_control_hr_records",
            ["EmployeeRecords:Nextcloud:AppPassword"] = "fixture-hr-password",
            ["Projects:Nextcloud:UserName"] = "project_account",
            ["Projects:Nextcloud:AppPassword"] = "fixture-project-password",
            ["InternalDocuments:Nextcloud:UserName"] = "library_account",
            ["InternalDocuments:Nextcloud:AppPassword"] = "fixture-library-password"
        }).Build();
        using var server = new DavFixture();
        var transport = new DavClientFactory(server);
        var storage = new EmployeeRecordStorage(transport, configuration);
        check(storage.IsConfigured, "Expediente acepta una cuenta privada y una red interna de Nextcloud");

        configuration["EmployeeRecords:Nextcloud:UserName"] = "library_account";
        check(!storage.IsConfigured, "Expediente rechaza reutilizar el usuario de la biblioteca interna");
        configuration["EmployeeRecords:Nextcloud:UserName"] = "hn_control_hr_records";
        configuration["EmployeeRecords:Nextcloud:AppPassword"] = "fixture-project-password";
        check(!storage.IsConfigured, "Expediente rechaza reutilizar la credencial de Proyectos");
        configuration["EmployeeRecords:Nextcloud:AppPassword"] = "fixture-hr-password";

        var employeeId = Guid.NewGuid();
        var pdf = Encoding.ASCII.GetBytes("%PDF-1.7\nArchivo sintético de prueba\n%%EOF\n");
        check(await RejectedAsync(() => storage.SaveAsync(employeeId, File("ine.pdf", Encoding.ASCII.GetBytes("<html>Prueba</html>")), ct))
            && await RejectedAsync(() => storage.SaveAsync(employeeId, File("ine.png", pdf), ct))
            && await RejectedAsync(() => storage.SaveAsync(employeeId, File("../ine.pdf", pdf), ct))
            && await RejectedAsync(() => storage.SaveAsync(employeeId, File("ine.pdf", pdf, EmployeeRecordStorage.MaxBytes + 1L), ct))
            && server.Calls == 0, "Tipo binario, nombre y tamaño inválidos se rechazan antes de contactar a Nextcloud");

        var uploaded = await storage.SaveAsync(employeeId, File("Constancia RFC.PDF", pdf), ct);
        var path = $"/remote.php/dav/files/hn_control_hr_records/HNControl/EmployeeRecords/{employeeId:N}/{uploaded.BlobId:N}/original";
        check(server.Files.Keys.Single() == path && uploaded.Name == "Constancia RFC.PDF" && uploaded.Bytes == pdf.Length
            && uploaded.Sha256 == Convert.ToHexString(SHA256.HashData(pdf)).ToLowerInvariant()
            && uploaded.ContentType == "application/pdf" && transport.IsNamedClient && server.SafeRequests,
            "El expediente usa ruta inmutable por UUID, credencial dedicada y huella de los bytes enviados");

        var later = await storage.SaveAsync(employeeId, File("Mismo nombre.PDF", pdf), ct);
        check(later.BlobId != uploaded.BlobId && server.Files.Count == 2,
            "Cada carga de expediente reserva una ruta propia incluso si contiene los mismos bytes");
        await using (var verified = await storage.OpenVerifiedAsync(employeeId, uploaded.BlobId, uploaded.Name, uploaded.Bytes, uploaded.Sha256, ct))
            check(verified.Position == 0 && verified.ToArray().SequenceEqual(pdf), "La lectura verificada devuelve los bytes de la referencia exacta");
        check(await RejectedAsync(() => storage.OpenVerifiedAsync(Guid.NewGuid(), uploaded.BlobId, uploaded.Name, uploaded.Bytes, uploaded.Sha256, ct))
            && await RejectedAsync(() => storage.OpenVerifiedAsync(employeeId, uploaded.BlobId, "Otro tipo.png", uploaded.Bytes, uploaded.Sha256, ct))
            && await RejectedAsync(() => storage.OpenVerifiedAsync(employeeId, uploaded.BlobId, uploaded.Name, uploaded.Bytes + 1, uploaded.Sha256, ct)),
            "La lectura rechaza un blob fuera del expediente, tipo distinto y tamaño alterado");
        server.Files[path][9] ^= 1;
        check(await RejectedAsync(() => storage.OpenVerifiedAsync(employeeId, uploaded.BlobId, uploaded.Name, uploaded.Bytes, uploaded.Sha256, ct)),
            "Cambios en el contenido de Nextcloud impiden entregar el comprobante");

        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aQ1kAAAAASUVORK5CYII=");
        var image = await storage.SaveAsync(employeeId, File("INE.png", png), ct);
        var jpeg = new byte[] { 0xff, 0xd8, 0xff, 0xe0, 0xff, 0xd9 };
        var photo = await storage.SaveAsync(employeeId, File("CURP.jpeg", jpeg), ct);
        check(image.ContentType == "image/png" && photo.ContentType == "image/jpeg", "Es posible adjuntar comprobantes PNG y JPEG");
    }

    private static FormFile File(string name, byte[] data, long? length = null) =>
        new(new MemoryStream(data), 0, length ?? data.Length, "file", name);

    private static async Task<bool> RejectedAsync(Func<Task> action)
    {
        try { await action(); return false; }
        catch (EmployeeRecordStorageException) { return true; }
    }

    private sealed class DavClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public bool IsNamedClient { get; private set; } = true;
        public HttpClient CreateClient(string name)
        {
            IsNamedClient &= name == NextcloudProjectDocuments.ClientName;
            return new(handler, disposeHandler: false);
        }
    }

    private sealed class DavFixture : HttpMessageHandler
    {
        private readonly HashSet<string> folders = [];
        public Dictionary<string, byte[]> Files { get; } = [];
        public int Calls { get; private set; }
        public bool SafeRequests { get; private set; } = true;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var uri = request.RequestUri!;
            var path = uri.AbsolutePath;
            SafeRequests &= uri.Host == "hn-project-tools-nextcloud" && request.Headers.Host == "cloud.example.test"
                && request.Headers.Authorization?.Scheme == "Basic"
                && request.Headers.Authorization.Parameter == Convert.ToBase64String(Encoding.UTF8.GetBytes("hn_control_hr_records:fixture-hr-password"));
            if (request.Method.Method == "PROPFIND")
            {
                if (!folders.Contains(path)) return new(HttpStatusCode.NotFound);
                XNamespace d = "DAV:";
                var xml = new XElement(d + "multistatus", new XElement(d + "response", new XElement(d + "href", path),
                    new XElement(d + "propstat", new XElement(d + "prop", new XElement(d + "resourcetype", new XElement(d + "collection"))),
                        new XElement(d + "status", "HTTP/1.1 200 OK"))));
                return new(HttpStatusCode.MultiStatus) { Content = new StringContent(xml.ToString(), Encoding.UTF8, "application/xml") };
            }
            if (request.Method.Method == "MKCOL")
                return new(folders.Add(path) ? HttpStatusCode.Created : HttpStatusCode.MethodNotAllowed);
            if (request.Method == HttpMethod.Put)
            {
                SafeRequests &= request.Headers.IfNoneMatch.Single().Tag == "*";
                var data = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                return new(Files.TryAdd(path, data) ? HttpStatusCode.Created : HttpStatusCode.PreconditionFailed);
            }
            return Files.TryGetValue(path, out var file)
                ? new(HttpStatusCode.OK) { Content = new ByteArrayContent(file) }
                : new(HttpStatusCode.NotFound);
        }
    }
}
