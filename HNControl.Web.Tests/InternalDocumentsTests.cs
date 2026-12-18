using System.Net;
using System.Security.Claims;
using System.Text;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using HNControl.Web.Services.InternalDocuments;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;

internal static class InternalDocumentsTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var ct = CancellationToken.None;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        await RunWorkflowAsync(db, check);
    }

    public static async Task RunPostgresAsync(Action<bool, string> check)
    {
        var connection = Environment.GetEnvironmentVariable("HNCONTROL_TEST_POSTGRES")
            ?? throw new InvalidOperationException("Configure HNCONTROL_TEST_POSTGRES for this test.");
        var schema = "documents_test_" + Guid.NewGuid().ToString("N");
        var scoped = new Npgsql.NpgsqlConnectionStringBuilder(connection) { SearchPath = schema, Pooling = false };
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(scoped.ConnectionString).Options);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var createSchema = $"CREATE SCHEMA {schema}";
        await db.Database.ExecuteSqlRawAsync(createSchema);
        await db.Database.ExecuteSqlRawAsync(db.Database.GenerateCreateScript());
        // Reproduce the original PostgreSQL check, which is absent from the EF model.
        await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "InternalDocumentEvents" ADD CHECK ("Kind" BETWEEN 1 AND 7)""");
        using var script = typeof(InternalDocumentWorkflow).Assembly.GetManifestResourceStream("HNControl.Web.Sql.20261210_internal_documents.sql")!;
        using var reader = new StreamReader(script);
        var upgrade = (await reader.ReadToEndAsync()).Replace("public.", schema + ".", StringComparison.Ordinal);
        await RunWorkflowAsync(db, check, upgrade);
        await transaction.RollbackAsync();
    }

    private static async Task RunWorkflowAsync(ApplicationDbContext db, Action<bool, string> check, string? upgrade = null)
    {
        var ct = CancellationToken.None;
        db.EmployeeProfiles.Add(new() { UserId = "owner", FullName = "Responsable de prueba", IsActive = true });
        await db.SaveChangesAsync(ct);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["InternalDocuments:Nextcloud:BaseUrl"] = "https://cloud.example.test",
            ["InternalDocuments:Nextcloud:UserName"] = "hn_control_library",
            ["InternalDocuments:Nextcloud:AppPassword"] = "fixture-library-password",
            ["Projects:Nextcloud:UserName"] = "project_account",
            ["Projects:Nextcloud:AppPassword"] = "fixture-project-password",
        }).Build();
        using var dav = new DavFixture();
        var access = new InternalDocumentAccess(new Actions());
        var storage = new InternalDocumentStorage(new DavFactory(dav), configuration);
        var workflow = new InternalDocumentWorkflow(db, access, storage);
        check(storage.IsConfigured, "Documentos internos acepta su conexión exclusiva de Nextcloud");
        configuration["InternalDocuments:Nextcloud:UserName"] = "project_account";
        check(!storage.IsConfigured, "Documentos internos rechaza la cuenta de expedientes de Proyectos");
        configuration["InternalDocuments:Nextcloud:UserName"] = "hn_control_library";

        var editor = Person("editor", "Noc.View", "Noc.Edit");
        var reviewer = Person("reviewer", "Noc.View", "Noc.Approve");
        var reader = Person("reader", "Noc.View");
        var outsider = Person("outsider", "General.View");
        var input = new InternalDocumentInput
        {
            Library = InternalDocumentLibrary.Noc, Kind = InternalDocumentKind.Procedure,
            Title = "Documento de prueba", Tags = "inventario, Operación, INVENTARIO",
            OwnerUserId = "owner", ChangeNote = "Solicitud de ejemplo"
        };
        var first = await workflow.SaveAsync(editor, null, input, File("Primera", "revision-1.txt"), ct);
        var editRights = await access.ForAsync(editor, ct);
        var readRights = await access.ForAsync(reader, ct);
        check(dav.Uploads.Count == 1 && dav.Uploads[0].Contains($"/HNControl/InternalLibrary/noc/{first.DocumentId:N}/")
            && dav.UsesExclusiveCredentials,
            "Documento se guarda en la raíz autorizada con credencial separada y protección de escritura");
        var working = await workflow.ListAsync(editRights, null, InternalDocumentListMode.Workflow, "operación", null, 1, ct);
        var publicList = await workflow.ListAsync(readRights, null, InternalDocumentListMode.Published, "operación", null, 1, ct);
        check(working.Items.Single().RevisionId == first.RevisionId && working.Items.Single().Tags == "inventario, Operación"
            && publicList.Total == 0 && await workflow.DetailAsync(reader, first.DocumentId, first.RevisionId, ct) is null,
            "El borrador se encuentra por etiqueta sólo desde la cola editorial");
        check(await workflow.DetailAsync(outsider, first.DocumentId, first.RevisionId, ct) is null
            && await ThrowsAsync<UnauthorizedAccessException>(() => workflow.DownloadAsync(reader, first.DocumentId, first.RevisionId, ct)),
            "La ficha y la descarga directa aplican permiso de área y visibilidad de revisión");

        var draft = (await workflow.DetailAsync(editor, first.DocumentId, first.RevisionId, ct))!;
        await workflow.TransitionAsync(editor, first.DocumentId, first.RevisionId, draft.Document.WorkflowVersion, InternalDocumentEventKind.Submitted, null, ct);
        var reviewing = (await workflow.DetailAsync(reviewer, first.DocumentId, first.RevisionId, ct))!;
        check(reviewing.Selected.State == InternalDocumentState.InReview
            && await ThrowsAsync<UnauthorizedAccessException>(() => workflow.TransitionAsync(editor, first.DocumentId,
                first.RevisionId, reviewing.Document.WorkflowVersion, InternalDocumentEventKind.Published, null, ct)),
            "La publicación requiere el permiso de aprobación y la revisión previamente enviada");
        check(await ThrowsAsync<InternalDocumentException>(() => workflow.TransitionAsync(reviewer, first.DocumentId,
                Guid.NewGuid(), reviewing.Document.WorkflowVersion, InternalDocumentEventKind.Published, null, ct))
            && await ThrowsAsync<InternalDocumentException>(() => workflow.TransitionAsync(reviewer, first.DocumentId,
                first.RevisionId, draft.Document.WorkflowVersion, InternalDocumentEventKind.Published, null, ct)),
            "La aprobación rechaza una revisión distinta y una ficha desactualizada");

        dav.CorruptDownloads = true;
        check(await ThrowsAsync<InternalDocumentException>(() => workflow.TransitionAsync(reviewer, first.DocumentId,
                first.RevisionId, reviewing.Document.WorkflowVersion, InternalDocumentEventKind.Published, null, ct))
            && await workflow.FindPublishedReferenceAsync(reader, first.RevisionId, ct) is null,
            "Una huella distinta bloquea la publicación de la revisión");
        dav.CorruptDownloads = false;
        await workflow.TransitionAsync(reviewer, first.DocumentId, first.RevisionId, reviewing.Document.WorkflowVersion,
            InternalDocumentEventKind.Published, "Prueba aprobada", ct);
        var published = (await workflow.DetailAsync(editor, first.DocumentId, null, ct))!;
        check(published.Document.PublishedRevisionNumber == 1 && published.Selected.PublishedAt.HasValue
            && published.Events.Any(x => x.Kind == InternalDocumentEventKind.Published && x.RevisionNumber == 1 && x.ActorName == "reviewer")
            && (await workflow.ListPublishedReferencesAsync(reader, ct)).Single().RevisionId == first.RevisionId,
            "La publicación conserva el actor, la revisión exacta y la referencia vigente");

        input.Title = "Nombre del borrador siguiente";
        input.WorkflowVersion = published.Document.WorkflowVersion;
        var second = await workflow.SaveAsync(editor, first.DocumentId, input, File("Segunda", "revision-2.txt"), ct);
        var currentForReader = (await workflow.DetailAsync(reader, first.DocumentId, null, ct))!;
        check(second.Number == 2 && dav.Uploads.Distinct().Count() == 2 && currentForReader.Selected.Title == "Documento de prueba"
            && currentForReader.PublishedHistory.Single().RevisionId == first.RevisionId
            && await workflow.FindPublishedReferenceAsync(reader, second.RevisionId, ct) is null
            && (await workflow.ListAsync(readRights, null, InternalDocumentListMode.Published, "borrador", null, 1, ct)).Total == 0,
            "Cambiar título y archivo del borrador conserva intacta la publicación y su búsqueda");

        var (file, name) = await workflow.DownloadAsync(reader, first.DocumentId, first.RevisionId, ct);
        using (var contents = new StreamReader(file))
            check(name == "revision-1.txt" && await contents.ReadToEndAsync(ct) == "Primera",
                "La descarga recupera los bytes de la publicación exacta");
        check(await db.Set<InternalDocumentEvent>().AnyAsync(x => x.RevisionId == first.RevisionId
            && x.Kind == InternalDocumentEventKind.Downloaded && x.ActorUserId == "reader", ct),
            "La descarga audita el identificador del usuario y la revisión");

        var draft2 = (await workflow.DetailAsync(reviewer, first.DocumentId, second.RevisionId, ct))!;
        await workflow.TransitionAsync(editor, first.DocumentId, second.RevisionId, draft2.Document.WorkflowVersion,
            InternalDocumentEventKind.Submitted, null, ct);
        var waiting = (await workflow.DetailAsync(reviewer, first.DocumentId, second.RevisionId, ct))!;
        await workflow.TransitionAsync(reviewer, first.DocumentId, second.RevisionId, waiting.Document.WorkflowVersion,
            InternalDocumentEventKind.Returned, "Revisar contenido", ct);
        var returned = (await workflow.DetailAsync(editor, first.DocumentId, second.RevisionId, ct))!;
        check(returned.Selected.State == InternalDocumentState.Draft && returned.Events.Any(x => x.Kind == InternalDocumentEventKind.Returned
            && x.RevisionNumber == 2 && x.Note == "Revisar contenido") && returned.Document.PublishedRevisionNumber == 1,
            "Devolver una revisión deja trazabilidad del motivo y conserva la publicación vigente");
        await workflow.TransitionAsync(editor, first.DocumentId, second.RevisionId, returned.Document.WorkflowVersion,
            InternalDocumentEventKind.Submitted, null, ct);
        var waitingAgain = (await workflow.DetailAsync(reviewer, first.DocumentId, second.RevisionId, ct))!;
        await workflow.TransitionAsync(reviewer, first.DocumentId, second.RevisionId, waitingAgain.Document.WorkflowVersion,
            InternalDocumentEventKind.Published, null, ct);
        var updated = (await workflow.DetailAsync(reader, first.DocumentId, null, ct))!;
        check(updated.Selected.Id == second.RevisionId && updated.PublishedHistory.Select(x => x.RevisionId).SequenceEqual([second.RevisionId, first.RevisionId])
            && (await workflow.FindPublishedReferenceAsync(reader, first.RevisionId, ct))?.RevisionId == first.RevisionId,
            "La nueva publicación conserva el enlace y la revisión publicada anterior en el histórico");

        await workflow.TransitionAsync(reviewer, first.DocumentId, second.RevisionId, updated.Document.WorkflowVersion,
            InternalDocumentEventKind.Archived, "Fin de vigencia", ct);
        check((await workflow.ListPublishedReferencesAsync(reader, ct)).Count == 0
            && (await workflow.ListAsync(readRights, null, InternalDocumentListMode.Archived, null, null, 1, ct)).Items.Single().RevisionId == second.RevisionId
            && await workflow.FindPublishedReferenceAsync(reader, first.RevisionId, ct) is not null
            && await workflow.FindPublishedReferenceAsync(outsider, first.RevisionId, ct) is null,
            "El archivo retira el documento de vigentes y preserva su referencia habilitada por área");

        var archived = (await workflow.DetailAsync(reviewer, first.DocumentId, null, ct))!;
        check(await ThrowsAsync<UnauthorizedAccessException>(() => workflow.TransitionAsync(editor, first.DocumentId,
                second.RevisionId, archived.Document.WorkflowVersion, InternalDocumentEventKind.Restored, null, ct))
            && await ThrowsAsync<InternalDocumentException>(() => workflow.TransitionAsync(reviewer, first.DocumentId,
                first.RevisionId, archived.Document.WorkflowVersion, InternalDocumentEventKind.Restored, null, ct)),
            "Reactivar requiere permiso de aprobación y la última publicación archivada");
        if (upgrade is not null)
        {
            try
            {
                await workflow.TransitionAsync(reviewer, first.DocumentId, second.RevisionId, archived.Document.WorkflowVersion,
                    InternalDocumentEventKind.Restored, null, ct);
                throw new Exception("The old PostgreSQL check should reject Restored.");
            }
            catch (InternalDocumentException ex) when (ex.Message.Contains("20261210_internal_documents.sql"))
            {
                db.ChangeTracker.Clear();
                var unchanged = (await workflow.DetailAsync(reviewer, first.DocumentId, null, ct))!;
                check(unchanged.Document.ArchivedAt.HasValue && unchanged.Events.All(x => x.Kind != InternalDocumentEventKind.Restored),
                    "La restricción anterior deja el documento archivado y se indica cómo actualizar la base");
            }
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
            command.CommandText = upgrade;
            await command.ExecuteNonQueryAsync();
            await command.ExecuteNonQueryAsync();
        }
        await workflow.TransitionAsync(reviewer, first.DocumentId, second.RevisionId, archived.Document.WorkflowVersion,
            InternalDocumentEventKind.Restored, "Vuelve a consulta", ct);
        var restored = (await workflow.DetailAsync(reviewer, first.DocumentId, null, ct))!;
        check(restored.Document.ArchivedAt == null && restored.Selected.PublishedAt == archived.Selected.PublishedAt
            && restored.Events.Any(x => x.Kind == InternalDocumentEventKind.Restored && x.Note == "Vuelve a consulta")
            && (await workflow.ListAsync(readRights, null, InternalDocumentListMode.Published, null, null, 1, ct)).Items.Single().RevisionId == second.RevisionId,
            "La reactivación conserva la revisión aprobada y la vuelve a mostrar en Vigentes");

        var neverPublished = await workflow.SaveAsync(editor, null, input, File("Contrato", "contrato.txt"), ct);
        var unapproved = (await workflow.DetailAsync(reviewer, neverPublished.DocumentId, null, ct))!;
        await workflow.TransitionAsync(reviewer, neverPublished.DocumentId, neverPublished.RevisionId, unapproved.Document.WorkflowVersion,
            InternalDocumentEventKind.Archived, null, ct);
        var archivedDraft = (await workflow.DetailAsync(reviewer, neverPublished.DocumentId, null, ct))!;
        dav.CorruptDownloads = true;
        check(await ThrowsAsync<InternalDocumentException>(() => workflow.TransitionAsync(reviewer, neverPublished.DocumentId,
            neverPublished.RevisionId, archivedDraft.Document.WorkflowVersion, InternalDocumentEventKind.Restored, null, ct)),
            "El archivo se verifica antes de publicar al reactivar");
        dav.CorruptDownloads = false;
        await workflow.TransitionAsync(reviewer, neverPublished.DocumentId, neverPublished.RevisionId, archivedDraft.Document.WorkflowVersion,
            InternalDocumentEventKind.Restored, "Aprobado al reactivar", ct);
        var firstPublication = (await workflow.DetailAsync(reviewer, neverPublished.DocumentId, null, ct))!;
        check(firstPublication.Document.ArchivedAt == null && firstPublication.Document.PublishedRevisionNumber == 1
            && firstPublication.Events.Any(x => x.Kind == InternalDocumentEventKind.Published)
            && firstPublication.Events.Any(x => x.Kind == InternalDocumentEventKind.Restored)
            && (await workflow.ListPublishedReferencesAsync(reader, ct)).Any(x => x.DocumentId == neverPublished.DocumentId),
            "Un aprobador puede publicar la primera revisión de un documento archivado y se auditan ambas acciones");
    }

    private static ClaimsPrincipal Person(string id, params string[] permissions) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, id), new Claim(ClaimTypes.Name, id),
            .. permissions.Select(permission => new Claim("access", "InternalDocuments." + permission))], "fixture"));

    private static IFormFile File(string contents, string name)
    {
        var buffer = Encoding.UTF8.GetBytes(contents);
        return new FormFile(new MemoryStream(buffer), 0, buffer.Length, "file", name);
    }

    private static async Task<bool> ThrowsAsync<T>(Func<Task> operation) where T : Exception
    {
        try { await operation(); return false; }
        catch (T) { return true; }
    }

    private sealed class Actions : IActionAccessService
    {
        public Task<HashSet<string>> GetAllowedActionsAsync(ClaimsPrincipal user) =>
            Task.FromResult(user.FindAll("access").Select(x => x.Value).ToHashSet(StringComparer.OrdinalIgnoreCase));
        public Task<bool> HasActionAsync(ClaimsPrincipal user, string actionKey) =>
            Task.FromResult(user.FindAll("access").Any(x => x.Value == actionKey));
    }

    private sealed class DavFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class DavFixture : HttpMessageHandler
    {
        private readonly HashSet<string> folders = [];
        private readonly Dictionary<string, byte[]> bodies = [];
        public bool CorruptDownloads { get; set; }
        public bool UsesExclusiveCredentials { get; private set; } = true;
        public List<string> Uploads { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var expected = Convert.ToBase64String(Encoding.UTF8.GetBytes("hn_control_library:fixture-library-password"));
            UsesExclusiveCredentials &= request.Headers.Authorization?.Parameter == expected;
            if (request.Method.Method == "PROPFIND")
            {
                if (!folders.Contains(path)) return new(HttpStatusCode.NotFound);
                return new(HttpStatusCode.MultiStatus)
                {
                    Content = new StringContent($"""
                        <d:multistatus xmlns:d="DAV:"><d:response><d:href>{path}</d:href>
                        <d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop>
                        <d:status>HTTP/1.1 200 OK</d:status></d:propstat></d:response></d:multistatus>
                        """, Encoding.UTF8, "application/xml")
                };
            }
            if (request.Method.Method == "MKCOL")
                return new(folders.Add(path) ? HttpStatusCode.Created : HttpStatusCode.MethodNotAllowed);
            if (request.Method == HttpMethod.Put)
            {
                UsesExclusiveCredentials &= request.Headers.IfNoneMatch.Single().Tag == "*";
                if (bodies.ContainsKey(path)) return new(HttpStatusCode.PreconditionFailed);
                bodies.Add(path, await request.Content!.ReadAsByteArrayAsync(ct));
                Uploads.Add(path);
                return new(HttpStatusCode.Created);
            }
            if (request.Method == HttpMethod.Get && bodies.TryGetValue(path, out var body))
            {
                var reply = body.ToArray();
                if (CorruptDownloads) reply[0] ^= 1;
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(reply) };
            }
            return new(HttpStatusCode.NotFound);
        }
    }
}
