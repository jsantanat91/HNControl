using HNControl.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Services;

internal static class ClientContactDirectory
{
    // Serialize contact changes across projects and the client profile until the caller commits.
    internal static async Task LockAsync(ApplicationDbContext db, Guid clientId, CancellationToken ct)
    {
        if (db.Database.IsNpgsql())
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM \"Clients\" WHERE \"Id\" = {clientId} FOR NO KEY UPDATE", ct);
    }
}
