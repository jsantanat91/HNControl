using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace HNControl.Web.Services;

public sealed partial class ZohoBooksEstimates
{
    private static readonly string[] EstimateStatuses = ["draft", "sent", "accepted", "declined", "expired", "invoiced"];
    public static IReadOnlyList<string> EstimateStatusFilters { get; } = Array.AsReadOnly(EstimateStatuses);

    public async Task<EstimatePage> ListEstimatesAsync(string? search, string? status, DateOnly? from, DateOnly? until,
        int page, string? customerId, CancellationToken ct)
    {
        search = search?.Trim();
        if (search is { Length: > 100 } || (!string.IsNullOrEmpty(status) && !EstimateStatuses.Contains(status))
            || from > until || page is < 1 or > 2000
            || (!string.IsNullOrEmpty(customerId) && !ZohoBooksCredentials.IsNumericId(customerId)))
            throw new ArgumentException("Revisa los filtros de estimaciones.");

        var settings = await RequireConnectionAsync(ct);
        var query = new Dictionary<string, string?>
        {
            ["page"] = page.ToString(CultureInfo.InvariantCulture),
            ["per_page"] = "25",
            ["sort_column"] = "date",
            ["sort_order"] = "D"
        };
        if (!string.IsNullOrEmpty(search)) query["search_text"] = search;
        if (!string.IsNullOrEmpty(status)) query["status"] = status;
        if (from.HasValue) query["date_start"] = from.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (until.HasValue) query["date_end"] = until.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(customerId)) query["customer_id"] = customerId;

        var root = await ReadZohoJsonAsync(settings, "estimates" + QueryString.Create(query), ct);
        if (!root.TryGetProperty("estimates", out var estimates) || estimates.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Zoho Books no devolvió el listado de estimaciones.");
        var rows = estimates.EnumerateArray()
            .Where(row => ZohoBooksCredentials.IsNumericId(ReadValue(row, "estimate_id")))
            .Select(ReadEstimateSummary)
            .Where(row => string.IsNullOrEmpty(customerId) || row.CustomerId == customerId)
            .ToList();
        var hasMore = root.TryGetProperty("page_context", out var pagination) && pagination.ValueKind == JsonValueKind.Object
            && pagination.TryGetProperty("has_more_page", out var flag) && flag.ValueKind == JsonValueKind.True;
        return new(rows, hasMore, settings.OrganizationId, settings.DataCenter);
    }

    private static EstimateSummary ReadEstimateSummary(JsonElement estimate) => new(
        ReadValue(estimate, "estimate_id"), ReadValue(estimate, "estimate_number"), ReadValue(estimate, "customer_id"),
        ReadValue(estimate, "customer_name"), ReadValue(estimate, "status").Trim().ToLowerInvariant(),
        ReadValue(estimate, "currency_code"), ReadValue(estimate, "reference_number"),
        InvoiceDate(estimate, "date"), InvoiceDate(estimate, "expiry_date"), InvoiceNumber(estimate, "total"));

    public sealed record EstimateSummary(string Id, string Number, string CustomerId, string Customer, string Status,
        string Currency, string Reference, DateOnly? Date, DateOnly? ExpiryDate, decimal? Total);
    public sealed record EstimatePage(IReadOnlyList<EstimateSummary> Rows, bool HasMore, string OrganizationId, string DataCenter);
}
