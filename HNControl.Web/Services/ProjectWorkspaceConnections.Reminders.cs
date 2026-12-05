using System.Text.Json;

namespace HNControl.Web.Services;

public sealed partial class ProjectWorkspaceConnections
{
    internal async Task<ReminderCatalog> GetReminderCatalogAsync(CancellationToken ct)
    {
        var statusesTask = RequestAsync(HttpMethod.Get, "api/v3/statuses", null, ct);
        var typesTask = RequestAsync(HttpMethod.Get, "api/v3/types", null, ct);
        await Task.WhenAll(statusesTask, typesTask);
        return new ReminderCatalog(
            FilterCatalogItems(await statusesTask, "isClosed", JsonValueKind.False),
            FilterCatalogItems(await typesTask, "isMilestone", JsonValueKind.True));
    }

    internal async Task<IReadOnlyList<ReminderWorkPackage>> GetOpenMilestonesAsync(long workspaceId, ReminderCatalog catalog,
        DateOnly from, DateOnly through, CancellationToken ct)
    {
        if (catalog.OpenStatuses.Count == 0 || catalog.MilestoneTypes.Count == 0) return [];
        var filters = JsonSerializer.Serialize(new object[]
        {
            new { status_id = new { @operator = "=", values = catalog.OpenStatuses.Order().Select(Number).ToArray() } },
            new { type_id = new { @operator = "=", values = catalog.MilestoneTypes.Order().Select(Number).ToArray() } }
        });
        var query = $"{WorkPackageCollection(workspaceId)}?pageSize=50&filters={Uri.EscapeDataString(filters)}";
        var milestones = new List<ReminderWorkPackage>();
        var seen = new HashSet<long>();
        for (var offset = 1; ; offset++)
        {
            var result = await RequestWorkspaceAsync(HttpMethod.Get, $"{query}&offset={Number(offset)}", null, ct);
            var elements = Property(Property(result, "_embedded"), "elements");
            if (elements.ValueKind != JsonValueKind.Array || Integer(result, "total") is not long total)
                throw new JsonException("La colección de hitos de OpenProject no es válida.");
            foreach (var item in elements.EnumerateArray())
            {
                if (Integer(item, "id") is not long itemId || itemId <= 0 ||
                    LinkedId(LinkHref(item, "status"), "statuses") is not long status || !catalog.OpenStatuses.Contains(status) ||
                    LinkedId(LinkHref(item, "type"), "types") is not long type || !catalog.MilestoneTypes.Contains(type) ||
                    ParseDate(String(item, "date")) is not { } date || date < from || date > through)
                    continue;
                var project = LinkHref(item, "project");
                if (project.Length == 0) project = LinkHref(item, "workspace");
                var linked = LinkedId(project, "workspaces") ?? LinkedId(project, "projects");
                var title = String(item, "subject");
                if (linked == workspaceId && !string.IsNullOrWhiteSpace(title) && seen.Add(itemId))
                    milestones.Add(new(itemId, title, date));
            }
            if ((long)offset * 50 >= total || elements.GetArrayLength() == 0) return milestones;
        }
    }

    private static HashSet<long> FilterCatalogItems(JsonElement result, string flag, JsonValueKind state)
    {
        var elements = Property(Property(result, "_embedded"), "elements");
        if (elements.ValueKind != JsonValueKind.Array) throw new JsonException("Catálogo de hitos de OpenProject inválido.");
        return elements.EnumerateArray().Where(element => Property(element, flag).ValueKind == state)
            .Select(element => Integer(element, "id")).OfType<long>().Where(id => id > 0).ToHashSet();
    }

    internal sealed record ReminderCatalog(HashSet<long> OpenStatuses, HashSet<long> MilestoneTypes);
    internal sealed record ReminderWorkPackage(long Id, string Title, DateOnly Date);
}
