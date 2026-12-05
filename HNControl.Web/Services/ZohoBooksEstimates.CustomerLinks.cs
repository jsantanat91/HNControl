using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using System.Text.Json;
using ZohoClient = HNControl.Web.Services.ZohoClientInvoiceLinks.ZohoClient;

namespace HNControl.Web.Services;

public sealed partial class ZohoBooksEstimates
{
    internal async Task<IReadOnlyList<ZohoClient>> ReadDocumentCustomersAsync(IEnumerable<string> ids, IMemoryCache cache, CancellationToken ct)
    {
        var settings = await RequireConnectionAsync(ct);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(6));
        return await ReadLinkCustomersAsync(settings, ids, cache, deadline.Token, ct);
    }

    internal async Task<IReadOnlyList<ZohoClient>> FindDocumentCustomersAsync(ZohoClientInvoiceLinks.LocalClient local, string? exactId,
        IReadOnlyList<ZohoCustomerReference> previous, IMemoryCache cache, CancellationToken ct)
    {
        var settings = await RequireConnectionAsync(ct);
        if (!string.IsNullOrEmpty(exactId))
        {
            if (!ZohoBooksCredentials.IsNumericId(exactId)) throw new InvalidOperationException("La cuenta de Zoho Books no es válida.");
            return [LinkIdentity(await ReadCustomerAccountAsync(settings, exactId, ct))];
        }

        var ids = new HashSet<string>(previous.Where(x => x.OrganizationId == settings.OrganizationId && x.DataCenter == settings.DataCenter
            && ZohoBooksCredentials.IsNumericId(x.CustomerId)).Select(x => x.CustomerId), StringComparer.Ordinal);
        var queries = new[] { ("search_text", local.Name), ("email", local.BillingEmail), ("search_text", ValidOwnRfc(local.Rfc)) };
        foreach (var (filter, value) in queries)
        {
            var term = LevantamientoSurveyService.Clip(value, 100);
            if (term.Length == 0) continue;
            var matches = await ReadZohoJsonAsync(settings, "contacts" + QueryString.Create(new Dictionary<string, string?>
            {
                ["contact_type"] = "customer", ["per_page"] = "30", [filter] = term
            }), ct);
            if (!matches.TryGetProperty("contacts", out var list) || list.ValueKind != JsonValueKind.Array) continue;
            ids.UnionWith(list.EnumerateArray().Select(x => ReadValue(x, "contact_id")).Where(ZohoBooksCredentials.IsNumericId));
        }
        if (ids.Count > 30)
            throw new InvalidOperationException("Zoho devolvió muchas coincidencias. Abre una factura del cliente y usa su cuenta para filtrar.");

        return await ReadLinkCustomersAsync(settings, ids, cache, ct, ct);
    }

    private async Task<IReadOnlyList<ZohoClient>> ReadLinkCustomersAsync(ZohoBooksCredentials settings, IEnumerable<string> ids,
        IMemoryCache cache, CancellationToken deadline, CancellationToken ct)
    {
        var accounts = new List<ZohoClient>();
        foreach (var batch in ids.Chunk(5))
        {
            if (deadline.IsCancellationRequested) break;
            var results = await Task.WhenAll(batch.Select(id => ReadLinkCustomerAsync(settings, id, cache, deadline)));
            accounts.AddRange(results.OfType<ZohoClient>());
        }
        ct.ThrowIfCancellationRequested();
        return accounts;
    }

    private async Task<ZohoClient?> ReadLinkCustomerAsync(ZohoBooksCredentials settings, string id, IMemoryCache cache, CancellationToken ct)
    {
        var key = (nameof(ZohoClient), settings.OrganizationId, settings.DataCenter, id);
        if (cache.TryGetValue<ZohoClient>(key, out var existing)) return existing;
        try
        {
            var record = await ReadCustomerAccountAsync(settings, id, ct);
            return cache.Set(key, LinkIdentity(record), TimeSpan.FromMinutes(5));
        }
        catch (InvalidOperationException) { return null; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
    }

    private static ZohoClient LinkIdentity(ZohoCustomerAccount account) =>
        new(account.Customer.Id, account.Customer.Name, account.CompanyName, account.Rfc);
}
