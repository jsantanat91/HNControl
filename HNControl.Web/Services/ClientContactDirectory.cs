using System.Net.Mail;
using HNControl.Web.Data;
using HNControl.Web.Models;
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

    internal static async Task<int?> ImportSupportAsync(ApplicationDbContext db, Guid clientId,
        IReadOnlyList<SupportTicketsApi.Contact> contacts, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, clientId, ct);
        var client = await db.Clients.AsNoTracking().Where(x => x.Id == clientId && x.IsActive && !x.IsTemporaryLead)
            .Select(x => new { x.Email }).SingleOrDefaultAsync(ct);
        if (client is null) return null;

        var emails = (await db.ClientContacts.AsNoTracking().Where(x => x.ClientId == clientId)
            .Select(x => x.Email).ToListAsync(ct)).Select(x => x.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        emails.Add(client.Email?.Trim() ?? "");
        var added = 0;
        foreach (var contact in contacts)
        {
            if (contact?.Name?.Trim() is not { Length: > 0 and <= 180 } name
                || contact.Email?.Trim() is not { Length: > 0 and <= 256 } email
                || !MailAddress.TryCreate(email, out var address)
                || !string.Equals(address.Address, email, StringComparison.Ordinal)
                || !emails.Add(email))
                continue;

            db.ClientContacts.Add(new ClientContact
            {
                ClientId = clientId,
                Name = name,
                Email = email,
                Phone = contact.Phone?.Trim() is { Length: <= 60 } phone ? phone : "",
                Role = contact.Role?.Trim() is { Length: <= 120 } role ? role : ""
            });
            added++;
        }

        if (added > 0) await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return added;
    }
}
