using System.Globalization;
using System.Security.Claims;
using System.Text;
using HNControl.Web.Data;
using HNControl.Web.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace HNControl.Web.Services;

public sealed class ZohoClientInvoiceLinks(ApplicationDbContext db, IActionAccessService actions, ZohoBooksEstimates zoho, IMemoryCache cache)
{
    public sealed record ClientLink(Guid Id, string Name, string Code, bool RfcVerified = false);
    public sealed record ClientAccounts(ClientLink Client, IReadOnlyList<Account> Accounts);
    public sealed record Account(string Id, string Name);
    internal sealed record LocalClient(Guid Id, string Name, string Code, string? Rfc, string? BillingEmail, string? Owner);
    internal sealed record ZohoClient(string Id, string Name, string CompanyName, string Rfc);

    public async Task<IReadOnlyDictionary<string, ClientLink>> MatchAsync(ClaimsPrincipal actor, IEnumerable<string> customerIds, CancellationToken ct)
    {
        var access = await GetAccessAsync(actor);
        var ids = customerIds.Where(ZohoBooksCredentials.IsNumericId).Distinct().ToArray();
        if ((!access.All && access.Owner is null) || ids.Length == 0) return new Dictionary<string, ClientLink>();

        var clients = await GetClientsAsync(ct);
        var index = new ClientIndex(clients);
        var accounts = await zoho.ReadDocumentCustomersAsync(ids, cache, ct);
        var result = new Dictionary<string, ClientLink>();
        foreach (var account in accounts)
            if (index.Match(account) is { } client && CanView(client, access))
                result[account.Id] = Link(client) with { RfcVerified = OwnRfc(account.Rfc) is { Length: > 0 } rfc && rfc == OwnRfc(client.Rfc) };
        return result;
    }

    public async Task<ClientAccounts?> FindAccountsAsync(ClaimsPrincipal actor, Guid id, string? customerId, CancellationToken ct)
    {
        var access = await GetAccessAsync(actor);
        if (!access.All && access.Owner is null) return null;
        var clients = await GetClientsAsync(ct);
        var client = clients.SingleOrDefault(x => x.Id == id);
        if (client is null || !CanView(client, access)) return null;
        var known = await db.SolutionProposals.AsNoTracking()
            .Where(x => x.ClientId == id && x.ZohoCustomerId != null)
            .Select(x => new ZohoCustomerReference(x.ZohoOrganizationId!, x.ZohoDataCenter!, x.ZohoCustomerId!))
            .Distinct().ToListAsync(ct);
        known.InsertRange(0, await db.Set<ZohoClientBinding>().AsNoTracking()
            .Where(x => x.ClientId == id && !x.IsProvisional && x.ContactId != null)
            .Select(x => new ZohoCustomerReference(x.OrganizationId, x.DataCenter, x.ContactId!)).ToListAsync(ct));
        var candidates = await zoho.FindDocumentCustomersAsync(client, customerId, known, cache, ct);
        var index = new ClientIndex(clients);
        var accounts = candidates.Where(x => index.Match(x)?.Id == id)
            .Select(x => new Account(x.Id, x.Name)).OrderBy(x => x.Name).ThenBy(x => x.Id).ToList();
        return new ClientAccounts(Link(client), accounts);
    }

    private async Task<List<LocalClient>> GetClientsAsync(CancellationToken ct) => await db.Clients.AsNoTracking()
        .Select(x => new LocalClient(x.Id, x.Name, x.ClientCode, x.Rfc, x.BillingEmail ?? x.Email, x.OwnerUserId)).ToListAsync(ct);

    private async Task<(bool All, string? Owner)> GetAccessAsync(ClaimsPrincipal actor)
    {
        if (AppRoles.IsGlobalAdmin(actor) || await actions.HasActionAsync(actor, AppActions.ClientsView)) return (true, null);
        return (false, await actions.HasActionAsync(actor, AppActions.ClientsViewOwn)
            ? actor.FindFirstValue(ClaimTypes.NameIdentifier) : null);
    }

    private static bool CanView(LocalClient client, (bool All, string? Owner) access) => access.All
        || (!string.IsNullOrEmpty(access.Owner) && string.Equals(client.Owner, access.Owner, StringComparison.OrdinalIgnoreCase));

    private static ClientLink Link(LocalClient client) => new(client.Id, client.Name, client.Code);

    internal sealed class ClientIndex(IEnumerable<LocalClient> clients)
    {
        private readonly ILookup<string, LocalClient> byRfc = clients.ToLookup(x => OwnRfc(x.Rfc));
        private readonly ILookup<string, LocalClient> byName = clients.ToLookup(x => NormalizedName(x.Name));

        internal LocalClient? Match(ZohoClient account)
        {
            var rfc = OwnRfc(account.Rfc);
            if (rfc.Length > 0)
            {
                var fiscalMatches = byRfc[rfc].Take(2).ToArray();
                if (fiscalMatches.Length > 0) return fiscalMatches.Length == 1 ? fiscalMatches[0] : null;
            }

            var names = new[] { NormalizedName(account.Name), NormalizedName(account.CompanyName) };
            var matches = names.Where(x => x.Length > 0).Distinct().SelectMany(x => byName[x]).DistinctBy(x => x.Id).Take(2).ToArray();
            if (matches.Length != 1) return null;
            return rfc.Length == 0 || OwnRfc(matches[0].Rfc).Length == 0 ? matches[0] : null;
        }
    }

    private static string OwnRfc(string? value) => ZohoBooksEstimates.ValidOwnRfc(value);

    private static string NormalizedName(string name)
    {
        var words = new StringBuilder();
        foreach (var c in name.Normalize(NormalizationForm.FormD))
        {
            if (char.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(c) || c == '&') words.Append(char.ToUpperInvariant(c));
            else if (words.Length > 0 && words[^1] != ' ') words.Append(' ');
        }
        return words.ToString().TrimEnd();
    }
}
