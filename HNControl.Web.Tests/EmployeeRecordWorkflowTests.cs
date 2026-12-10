using System.Net;
using System.Security.Claims;
using System.Text;
using System.Xml.Linq;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using HNControl.Web.Services.EmployeeRecords;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

internal static class EmployeeRecordWorkflowTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var ct = CancellationToken.None;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        var profile = new EmployeeProfile { UserId = "empleado-baja", FullName = "Ejemplo de baja", EmployeeNumber = "HN-TEST", IsActive = false };
        var other = new EmployeeProfile { UserId = "empleado-otro", FullName = "Otro perfil" };
        db.AddRange(profile, other);
        await db.SaveChangesAsync(ct);

        var hr = Principal("rh", "Personal RH");
        var editor = Principal("captura", "Captura RH");
        var reader = Principal("consulta", "Consulta RH");
        var withoutPermissions = Principal(profile.UserId, "Empleado sin permiso");
        var rights = new AllowedActions
        {
            [hr.FindFirstValue(ClaimTypes.NameIdentifier)!] = [AppActions.EmployeeRecordsView, AppActions.EmployeeRecordsEdit, AppActions.EmployeeRecordsRevoke],
            [editor.FindFirstValue(ClaimTypes.NameIdentifier)!] = [AppActions.EmployeeRecordsView, AppActions.EmployeeRecordsEdit],
            [reader.FindFirstValue(ClaimTypes.NameIdentifier)!] = [AppActions.EmployeeRecordsView],
        };
        using var dav = new WebDav();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EmployeeRecords:Nextcloud:BaseUrl"] = "https://cloud.example.test",
            ["EmployeeRecords:Nextcloud:UserName"] = "hn_control_hr_records",
            ["EmployeeRecords:Nextcloud:AppPassword"] = "password-ficticio"
        }).Build();
        var storage = new EmployeeRecordStorage(new DavFactory(dav), configuration);
        var service = new EmployeeRecordService(db, storage, rights, NullLogger<EmployeeRecordService>.Instance);
        var blank = await service.ReadAsync(hr, profile.UserId, ct);
        check(blank is { IsActive: false, EmployeeNumber: "HN-TEST" } && blank.Checklist.Count == 7 &&
            blank.Checklist.Count(x => x.Required) == 4 && blank.Checklist.All(x => x.Current == null),
            "El expediente conserva la baja y muestra cuatro documentos principales y tres opcionales.");
        check(await RejectedAsync<UnauthorizedAccessException>(() => service.ReadAsync(withoutPermissions, profile.UserId, ct)) &&
            await RejectedAsync<UnauthorizedAccessException>(() => service.UploadAsync(reader, profile.UserId, EmployeeRecordDocumentKind.Ine,
                null, File("ine.pdf", "Sin permiso"), null, ct)) && dav.Files.Count == 0,
            "Ser empleado o tener consulta del expediente no concede permiso de carga.");

        var first = await service.UploadAsync(editor, profile.UserId, EmployeeRecordDocumentKind.Ine, null,
            File("INE.pdf", "Versión uno"), "Carga inicial", ct);
        check(await service.OpenAsync(reader, other.UserId, first, true, ct) == null &&
            await RejectedAsync<UnauthorizedAccessException>(() => service.OpenAsync(withoutPermissions, profile.UserId, first, false, ct)),
            "La versión se resuelve por empleado y exige permiso de expediente.");
        await service.VerifyAsync(editor, profile.UserId, first, ct);
        var checkedFile = (await service.ReadAsync(reader, profile.UserId, ct))!.Checklist.Single(x => x.Kind == EmployeeRecordDocumentKind.Ine).Current;
        check(checkedFile is { Version: 1, Status: EmployeeRecordDocumentStatus.Verified, VerifiedBy: "Captura RH" } &&
            checkedFile.VerifiedAt.HasValue, "La verificación optativa registra el actor y la versión exacta.");

        var second = await service.UploadAsync(editor, profile.UserId, EmployeeRecordDocumentKind.Ine, first,
            File("INE.pdf", "Versión dos"), null, ct);
        var after = (await service.ReadAsync(editor, profile.UserId, ct))!.Checklist.Single(x => x.Kind == EmployeeRecordDocumentKind.Ine);
        check(after.Current is { Version: 2, Status: EmployeeRecordDocumentStatus.Uploaded } && after.History.Single().Status == EmployeeRecordDocumentStatus.Replaced &&
            after.History.Single().VerifiedAt.HasValue && after.History.Single().Id == first && dav.Files.Count == 2,
            "El reemplazo guarda un archivo nuevo y preserva la versión y verificación anteriores.");
        await using (var historical = (await service.OpenAsync(reader, profile.UserId, first, false, ct))!.Content)
            check(Encoding.UTF8.GetString(historical.ToArray()).Contains("Versión uno", StringComparison.Ordinal),
                "RH puede abrir la versión reemplazada con sus bytes originales.");
        check(await RejectedAsync<EmployeeRecordException>(() => service.UploadAsync(editor, profile.UserId,
            EmployeeRecordDocumentKind.Ine, first, File("INE.pdf", "Ventana anterior"), null, ct)) && dav.Files.Count == 2,
            "Una sustitución con referencia obsoleta se rechaza antes de subir el archivo.");
        check(await RejectedAsync<UnauthorizedAccessException>(() => service.RevokeAsync(editor, profile.UserId, second, "Sin permiso", ct)) &&
            await RejectedAsync<EmployeeRecordException>(() => service.RevokeAsync(hr, profile.UserId, second, "   ", ct)),
            "Revocar requiere un permiso separado y un motivo explícito.");

        dav.AfterPut = () => service.RevokeAsync(hr, profile.UserId, second, "Retiro durante el reemplazo", ct);
        check(await RejectedAsync<EmployeeRecordException>(() => service.UploadAsync(editor, profile.UserId, EmployeeRecordDocumentKind.Ine,
            second, File("INE.pdf", "Carga huérfana"), null, ct)) && dav.Files.Count == 2 && dav.Deletes == 1,
            "Si el expediente cambia mientras se carga el archivo, la transacción se cancela y limpia sólo su blob nuevo.");
        var retired = (await service.ReadAsync(hr, profile.UserId, ct))!;
        var slot = retired.Checklist.Single(x => x.Kind == EmployeeRecordDocumentKind.Ine);
        check(slot.Current == null && slot.History.First() is { Status: EmployeeRecordDocumentStatus.Revoked, RevokedBy: "Personal RH" } &&
            slot.History.First().RevocationReason == "Retiro durante el reemplazo" && await service.OpenAsync(hr, profile.UserId, second, true, ct) == null,
            "Revocar el actual devuelve el tipo a pendiente y conserva la bitácora sin permitir abrir el archivo.");
        check(retired.Activity.Any(x => x is { Action: EmployeeRecordEventKind.Revoked, Version: 2, ActorName: "Personal RH" }) &&
            retired.Activity.Any(x => x is { Action: EmployeeRecordEventKind.Downloaded, Version: 1, ActorName: "Consulta RH" }),
            "La bitácora registra acceso privado y decisión con fecha, actor y versión.");

        var third = await service.UploadAsync(editor, profile.UserId, EmployeeRecordDocumentKind.Ine, null,
            File("INE actual.pdf", "Tercera versión"), null, ct);
        dav.AfterGet = () => service.RevokeAsync(hr, profile.UserId, third, "Revocación antes de entregar", ct);
        var newlyRevoked = await service.OpenAsync(reader, profile.UserId, third, false, ct);
        check(newlyRevoked == null && !await db.Set<EmployeeRecordEvent>().AnyAsync(x => x.DocumentId == third &&
            (x.Action == EmployeeRecordEventKind.Viewed || x.Action == EmployeeRecordEventKind.Downloaded), ct),
            "Una versión revocada mientras se lee no se entrega al navegador.");
        check((await service.ReadAsync(hr, profile.UserId, ct))!.Checklist.Single(x => x.Kind == EmployeeRecordDocumentKind.Ine)
            .History.First().Version == 3, "La numeración continúa después de retirar una versión.");
    }

    private static ClaimsPrincipal Principal(string id, string name) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, id), new Claim(ClaimTypes.Name, name), new Claim(ClaimTypes.Role, AppRoles.Employee)], "test-rh"));

    private static FormFile File(string name, string text)
    {
        var bytes = Encoding.UTF8.GetBytes($"%PDF-1.7\n{text}\n%%EOF\n");
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", name);
    }

    private static async Task<bool> RejectedAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); return false; }
        catch (T) { return true; }
    }

    private sealed class AllowedActions : Dictionary<string, string[]>, IActionAccessService
    {
        public Task<HashSet<string>> GetAllowedActionsAsync(ClaimsPrincipal user) =>
            Task.FromResult((TryGetValue(user.FindFirstValue(ClaimTypes.NameIdentifier)!, out var allowed) ? allowed : []).ToHashSet());
        public async Task<bool> HasActionAsync(ClaimsPrincipal user, string actionKey) => (await GetAllowedActionsAsync(user)).Contains(actionKey);
    }

    private sealed class DavFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class WebDav : HttpMessageHandler
    {
        private readonly HashSet<string> folders = [];
        public Dictionary<string, byte[]> Files { get; } = [];
        public int Deletes { get; private set; }
        public Func<Task>? AfterPut { get; set; }
        public Func<Task>? AfterGet { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            switch (request.Method.Method)
            {
                case "PROPFIND":
                    if (!folders.Contains(path)) return new(HttpStatusCode.NotFound);
                    XNamespace d = "DAV:";
                    var xml = new XElement(d + "multistatus", new XElement(d + "response",
                        new XElement(d + "href", path),
                        new XElement(d + "propstat", new XElement(d + "prop", new XElement(d + "resourcetype", new XElement(d + "collection"))),
                            new XElement(d + "status", "HTTP/1.1 200 OK"))));
                    return new(HttpStatusCode.MultiStatus) { Content = new StringContent(xml.ToString(), Encoding.UTF8, "application/xml") };
                case "MKCOL":
                    return new(folders.Add(path) ? HttpStatusCode.Created : HttpStatusCode.MethodNotAllowed);
                case "PUT":
                    Files.Add(path, await request.Content!.ReadAsByteArrayAsync(ct));
                    var afterPut = AfterPut;
                    AfterPut = null;
                    if (afterPut != null) await afterPut();
                    return new(HttpStatusCode.Created);
                case "DELETE":
                    Deletes++;
                    return new(Files.Remove(path) ? HttpStatusCode.NoContent : HttpStatusCode.NotFound);
                case "GET":
                    if (!Files.TryGetValue(path, out var bytes)) return new(HttpStatusCode.NotFound);
                    var afterGet = AfterGet;
                    AfterGet = null;
                    if (afterGet != null) await afterGet();
                    return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
                default:
                    throw new InvalidOperationException("Método DAV no probado.");
            }
        }
    }
}
