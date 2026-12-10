using System.Security.Claims;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Pages.EmployeeRecords;
using HNControl.Web.Services;
using HNControl.Web.Services.EmployeeRecords;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

internal static class EmployeeRecordPageTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var ct = CancellationToken.None;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        const string employeeId = "expediente-fixture";
        db.EmployeeProfiles.Add(new EmployeeProfile
        {
            UserId = employeeId, FullName = "Empleado de prueba", EmployeeNumber = "HN-EXP-01",
            ProfilePhotoStoragePath = "employees/expediente-fixture/profile/legacy.png", ProfilePhotoOriginalFileName = "legacy.png"
        });
        await db.SaveChangesAsync(ct);
        var photoStorage = new FixturePhotoStorage();
        var photos = new EmployeePhotoService(db, photoStorage);

        DetailsModel Page(params string[] keys)
        {
            var records = new EmployeeRecordService(db, null!, new PageActions(keys), NullLogger<EmployeeRecordService>.Instance);
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "rh-fixture"),
                new Claim(ClaimTypes.Role, AppRoles.Employee)], "fixture"));
            var context = new DefaultHttpContext { User = principal };
            context.Request.QueryString = new("?panel=1");
            var metadata = new EmptyModelMetadataProvider();
            return new DetailsModel(records, photos, db)
            {
                PageContext = new PageContext { HttpContext = context, ViewData = new ViewDataDictionary(metadata, new ModelStateDictionary()) },
                TempData = new TempDataDictionary(context, new ClientCommunicationTests.MemoryTempData())
            };
        }

        var denied = Page();
        check(await denied.OnGetAsync(employeeId, ct) is ForbidResult
            && await denied.OnGetPhotoAsync(employeeId, ct) is ForbidResult
            && await denied.OnGetPreviewAsync(employeeId, Guid.NewGuid(), ct) is ForbidResult && photoStorage.Reads == 0,
            "Expediente Razor: una URL directa no entrega ficha, foto ni documento sin permiso de consulta");
        var viewer = Page(AppActions.EmployeeRecordsView);
        check(await viewer.OnGetAsync(employeeId, ct) is PageResult && viewer.Record.HasPhoto && viewer.Embedded
            && viewer.Record.Checklist.Count(x => x.Required) == 4
            && viewer.Record.Checklist.Any(x => x.Kind == EmployeeRecordDocumentKind.Curp && !x.Required),
            "Expediente Razor: el acceso delegado muestra el expediente, la foto previa y el checklist dentro del panel");
        var photo = await viewer.OnGetPhotoAsync(employeeId, ct) as FileStreamResult;
        await using var photoContent = photo?.FileStream;
        check(photo?.ContentType == "image/png" && photoContent?.ReadByte() == 0x89
            && viewer.Response.Headers["X-Content-Type-Options"] == "nosniff" && photoStorage.Reads == 1,
            "Expediente Razor: el acceso delegado puede previsualizar una foto válida por la ruta protegida");
        check(DetailsModel.CanPreview("image/jpeg") && DetailsModel.CanPreview("image/png") && !DetailsModel.CanPreview("application/pdf"),
            "Expediente Razor: los PDF se entregan como adjuntos y las imágenes válidas tienen vista previa");
        check(await viewer.OnPostPhotoAsync(employeeId, null, ct) is ForbidResult
            && await viewer.OnPostUploadAsync(employeeId, EmployeeRecordDocumentKind.Ine, null, null, null, ct) is ForbidResult
            && await viewer.OnPostVerifyAsync(employeeId, Guid.NewGuid(), ct) is ForbidResult
            && await viewer.OnPostRevokeAsync(employeeId, Guid.NewGuid(), "Prueba", ct) is ForbidResult,
            "Expediente Razor: el rol de lectura no puede alterar foto, documentos ni verificaciones por POST directo");
        var editor = Page(AppActions.EmployeeRecordsView, AppActions.EmployeeRecordsEdit);
        check(await editor.OnPostPhotoAsync(employeeId, null, ct) is RedirectToPageResult redirect
            && redirect.RouteValues?["panel"] as string == "1" && editor.Error != null,
            "Expediente Razor: una carga inválida muestra el error y conserva el origen en el modal");
    }

    private sealed class PageActions(IEnumerable<string> keys) : IActionAccessService
    {
        public Task<HashSet<string>> GetAllowedActionsAsync(ClaimsPrincipal user) => Task.FromResult(keys.ToHashSet());
        public Task<bool> HasActionAsync(ClaimsPrincipal user, string actionKey) => Task.FromResult(keys.Contains(actionKey));
    }

    private sealed class FixturePhotoStorage : IFileStorage
    {
        public int Reads { get; private set; }

        public Task<(Stream stream, string contentType, string downloadName)> OpenAsync(string storagePath, string downloadName)
        {
            Reads++;
            if (storagePath != "employees/expediente-fixture/profile/legacy.png") throw new FileNotFoundException();
            return Task.FromResult<(Stream, string, string)>((new MemoryStream([0x89]), "image/png", downloadName));
        }

        public Task<(string storagePath, long sizeBytes)> SavePdfAsync(IFormFile file, string subFolder, string fileNameNoExt) => throw new NotSupportedException();
        public Task<(string storagePath, long sizeBytes, string contentType, string originalName)> SaveFileAsync(IFormFile file,
            string subFolder, string fileNameNoExt, string[] allowedExtensions, long maxBytes) => throw new NotSupportedException();
        public Task<(string storagePath, long sizeBytes, string contentType)> SaveBytesAsync(byte[] data, string subFolder,
            string fileNameWithExt, string contentType) => throw new NotSupportedException();
        public Task DeleteIfExistsAsync(string storagePath) => throw new NotSupportedException();
    }
}
