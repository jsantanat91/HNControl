using System.Globalization;
using System.Text.Json;

namespace HNControl.Web.Services;

public sealed partial class ProjectWorkspaceConnections
{
    private const string LocalOpenProject = "http://hn-project-tools-openproject:8080";
    private readonly IHttpClientFactory _clients;
    private readonly IConfiguration _configuration;

    public ProjectWorkspaceConnections(IHttpClientFactory clients, IConfiguration configuration)
    {
        _clients = clients;
        _configuration = configuration;
    }

    public Uri? OpenProjectBase => ReadBaseUrl("Projects:OpenProject:BaseUrl");
    public Uri? NextcloudBase => ReadBaseUrl("Projects:Nextcloud:BaseUrl");
    public bool CanReadSchedule => OpenProjectBase is not null && OpenProjectApiBase is not null &&
        !string.IsNullOrWhiteSpace(_configuration["Projects:OpenProject:ApiKey"]);
    private Uri? OpenProjectApiBase
    {
        get
        {
            var setting = _configuration["Projects:OpenProject:ApiBaseUrl"]?.Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(setting)) return OpenProjectBase;
            if (string.Equals(setting, LocalOpenProject, StringComparison.OrdinalIgnoreCase))
                return OpenProjectBase is { AbsolutePath: "/" } ? new Uri(LocalOpenProject + "/") : null;
            return ReadBaseUrl("Projects:OpenProject:ApiBaseUrl");
        }
    }

    public Uri? ProjectLink(long? projectId) => OpenProjectBase is { } root && projectId is > 0
        ? new Uri(root, $"projects/{Number(projectId.Value)}/work_packages")
        : null;

    public Uri? DocumentsLink(long? folderId) => NextcloudBase is { } root && folderId is > 0
        ? new Uri(root, $"index.php/f/{Number(folderId.Value)}")
        : null;

    public Task<ExternalSchedule> GetScheduleAsync(long projectId, CancellationToken ct) =>
        GetSchedulePageAsync(projectId, 1, ct);

    public async Task<ExternalSchedule> GetScheduleForAgendaAsync(long projectId, CancellationToken ct)
    {
        var first = await GetScheduleAsync(projectId, ct);
        if (first.Total <= 50) return first;
        var items = first.Items.ToList();
        foreach (var pages in Enumerable.Range(2, (first.Total - 1) / 50).Chunk(5))
        {
            var schedules = await Task.WhenAll(pages.Select(page => GetSchedulePageAsync(projectId, page, ct)));
            items.AddRange(schedules.SelectMany(schedule => schedule.Items));
        }
        return new ExternalSchedule(first.Total, items.DistinctBy(x => x.Id).ToList());
    }

    public async Task<ExternalSchedule> GetSchedulePageAsync(long projectId, int page, CancellationToken ct)
    {
        if (projectId <= 0)
            throw new ArgumentOutOfRangeException(nameof(projectId));
        var relative = $"api/v3/workspaces/{Number(projectId)}/work_packages?pageSize=50&filters=%5B%5D";
        if (page > 1) relative += $"&offset={Number(page)}";
        var root = await RequestWorkspaceAsync(HttpMethod.Get, relative, null, ct);
        var items = root.GetProperty("_embedded").GetProperty("elements").EnumerateArray()
            .Select(x => new ExternalWorkPackage(
                String(x, "subject"), DateField(x, "startDate"), DateField(x, "dueDate"),
                LinkTitle(x, "assignee"), LinkTitle(x, "status"),
                Integer(x, "id") ?? 0, Percentage(x), LinkTitle(x, "type")))
            .Take(50).ToList();
        return new ExternalSchedule(root.GetProperty("total").GetInt32(), items);
    }

    private Uri? ReadBaseUrl(string key)
    {
        var value = _configuration[key];
        if (!Uri.TryCreate(value?.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var root)
            || root.Scheme != Uri.UriSchemeHttps || string.IsNullOrWhiteSpace(root.Host)
            || root.UserInfo.Length != 0 || root.Query.Length != 0 || root.Fragment.Length != 0)
            return null;
        return root;
    }

    private static string Number(long number) => number.ToString(CultureInfo.InvariantCulture);

    private static string String(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.String } value
            ? value.GetString() ?? ""
            : "";

    private static string LinkTitle(JsonElement item, string name) =>
        String(Property(Property(item, "_links"), name), "title");

    public sealed record ExternalWorkPackage(string Subject, string Start, string Due, string Assignee, string Status,
        long Id = 0, int? Progress = null, string Type = "");
    public sealed record ExternalSchedule(int Total, IReadOnlyList<ExternalWorkPackage> Items);
}
