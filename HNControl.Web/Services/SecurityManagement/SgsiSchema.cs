using HNControl.Web.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace HNControl.Web.Services.SecurityManagement;

public static class SgsiSchema
{
    public static async Task EnsureAsync(ApplicationDbContext db)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(71835426)");
        foreach (var file in new[] { "internal_documents", "sgsi_registry", "sgsi_operations", "sgsi_audit", "employee_records" })
        {
            var name = $"HNControl.Web.Sql.20261210_{file}.sql";
            using var stream = typeof(SgsiSchema).Assembly.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"Falta el recurso {name}.");
            using var reader = new StreamReader(stream);
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = transaction.GetDbTransaction();
            command.CommandText = await reader.ReadToEndAsync();
            await command.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
    }
}
