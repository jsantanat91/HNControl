using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using HNControl.Web.Services.EmployeeRecords;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

internal static class EmployeeRecordPhotoTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        const string employee = "photo-test";
        db.EmployeeProfiles.Add(new EmployeeProfile { UserId = employee, FullName = "Expediente de prueba", IsActive = true });
        await db.SaveChangesAsync();
        var directory = Path.Combine(Path.GetTempPath(), $"employee-photo-{Guid.NewGuid():N}");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storage:BasePath"] = directory
        }).Build();
        var photos = new EmployeePhotoService(db, new LocalFileStorage(configuration));
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIHWP4z8DwHwAFgAI/ScLbtAAAAABJRU5ErkJggg==");
        await using var photoContent = new MemoryStream(png);
        using var invalidContent = new MemoryStream("Esta imagen es inválida."u8.ToArray());
        var photo = new FormFile(photoContent, 0, photoContent.Length, "file", "foto.png") { Headers = new HeaderDictionary() };
        var invalid = new FormFile(invalidContent, 0, invalidContent.Length, "file", "falsa.png") { Headers = new HeaderDictionary() };
        try
        {
            check(await photos.ReplaceAsync(employee, photo, CancellationToken.None), "Expediente: carga de foto actualiza la ficha");
            var first = await db.EmployeeProfiles.AsNoTracking().SingleAsync(x => x.UserId == employee);
            check(first.ProfilePhotoContentType == "image/png" && first.ProfilePhotoStoragePath?.StartsWith("employees/") == true,
                "Expediente: foto usa una ruta privada y tipo verificado");
            var refused = false;
            try { await photos.ReplaceAsync(employee, invalid, CancellationToken.None); }
            catch (InvalidOperationException) { refused = true; }
            var second = await db.EmployeeProfiles.AsNoTracking().SingleAsync(x => x.UserId == employee);
            var (stream, contentType, _) = await photos.OpenAsync(second.ProfilePhotoStoragePath, second.ProfilePhotoOriginalFileName);
            await using (stream)
            using (var read = new MemoryStream())
            {
                await stream.CopyToAsync(read);
                check(refused && second.ProfilePhotoStoragePath == first.ProfilePhotoStoragePath && contentType == "image/png"
                    && png.SequenceEqual(read.ToArray()), "Expediente: imagen inválida conserva la foto anterior");
            }
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
