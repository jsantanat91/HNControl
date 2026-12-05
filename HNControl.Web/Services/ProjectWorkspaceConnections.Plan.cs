using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HNControl.Web.Services;

public sealed partial class ProjectWorkspaceConnections
{
    public async Task<PlanProject> GetPlanProjectAsync(long projectId, CancellationToken ct)
    {
        var result = await RequestAsync(HttpMethod.Get, $"api/v3/projects/{Number(projectId)}", null, ct);
        var project = ReadProject(result);
        return project.Id == projectId ? project : throw new JsonException("Unexpected project identifier.");
    }

    public async Task<PlanProject> CreatePlanProjectAsync(Guid controlId, string title, string objective, CancellationToken ct)
    {
        var identifier = $"hn-{controlId:N}";
        var name = title.Trim();
        var payload = new { identifier, name, @public = false, description = new { raw = objective } };
        try
        {
            var review = await RequestAsync(HttpMethod.Post, "api/v3/projects/form", payload, ct);
            RequireCommit(review);
            return ReadProject(await RequestAsync(HttpMethod.Post, "api/v3/projects", payload, ct));
        }
        catch (PlanRequestException ex) when (ex.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict)
        {
            // A retry after a successful remote creation may hit the unique project identifier.
            var filters = JsonSerializer.Serialize(new[] { new { name_and_identifier = new { @operator = "=", values = new[] { identifier } } } });
            var result = await RequestAsync(HttpMethod.Get, $"api/v3/projects?filters={Uri.EscapeDataString(filters)}", null, ct);
            var projects = Property(Property(result, "_embedded"), "elements");
            if (projects.ValueKind == JsonValueKind.Array)
            {
                foreach (var project in projects.EnumerateArray())
                    if (String(project, "_type") == "Project" && String(project, "identifier") == identifier
                        && Property(project, "public").ValueKind == JsonValueKind.False)
                        return ReadProject(project);
            }
            throw;
        }
    }

    public async Task<PlanWorkPackage> GetPlanWorkPackageAsync(long projectId, long packageId, CancellationToken ct)
    {
        var result = await RequestAsync(HttpMethod.Get, PackagePath(packageId), null, ct);
        var package = ReadPackage(result);
        if (package.Id != packageId || package.ProjectId != projectId)
            throw new PlanRequestException(HttpStatusCode.NotFound, "El paquete no pertenece al plan de este proyecto.");
        return package;
    }

    internal async Task<IReadOnlyList<PlanActivity>> GetRecentPlanActivitiesAsync(PlanWorkPackage package,
        bool includeInternal, CancellationToken ct)
    {
        var result = await RequestAsync(HttpMethod.Get, $"{PackagePath(package.Id)}/activities", null, ct);
        var elements = Property(Property(result, "_embedded"), "elements");
        if (elements.ValueKind != JsonValueKind.Array) throw new JsonException("The activity collection has no elements.");
        var recent = elements.EnumerateArray()
            .Where(item => LinkedId(LinkHref(item, "workPackage"), "work_packages") == package.Id)
            .Where(item => includeInternal || Property(item, "internal").ValueKind != JsonValueKind.True)
            .OrderByDescending(item => ActivityDate(item))
            .ThenByDescending(item => Integer(item, "id"))
            .Take(10)
            .ToList();
        var authorIds = recent.Where(item => string.IsNullOrWhiteSpace(LinkTitle(item, "user")))
            .Select(item => LinkedId(LinkHref(item, "user"), "users")).OfType<long>().Distinct();
        var authors = (await Task.WhenAll(authorIds.Select(async id => (Id: id, Name: await GetActivityAuthorAsync(id, ct)))))
            .ToDictionary(author => author.Id, author => author.Name);
        return recent.Select(item =>
        {
            var author = LinkTitle(item, "user");
            if (string.IsNullOrWhiteSpace(author) && LinkedId(LinkHref(item, "user"), "users") is long id)
                author = authors.GetValueOrDefault(id) ?? "";
            var details = Property(item, "details");
            IReadOnlyList<string> changes = details.ValueKind == JsonValueKind.Array
                ? details.EnumerateArray().Select(change => String(change, "raw")).Where(text => !string.IsNullOrWhiteSpace(text)).ToList()
                : [];
            return new PlanActivity(ActivityDate(item), Integer(item, "version"), author, String(Property(item, "comment"), "raw"),
                changes, Property(item, "internal").ValueKind == JsonValueKind.True);
        }).ToList();
    }

    private async Task<string> GetActivityAuthorAsync(long id, CancellationToken ct)
    {
        try
        {
            var user = await RequestAsync(HttpMethod.Get, $"api/v3/users/{Number(id)}", null, ct);
            if (Integer(user, "id") != id) return "";
            var fullName = $"{String(user, "firstName")} {String(user, "lastName")}".Trim();
            return fullName.Length > 0 ? fullName : LinkTitle(user, "self");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return "";
        }
    }

    private static DateTimeOffset? ActivityDate(JsonElement activity) =>
        DateTimeOffset.TryParse(String(activity, "createdAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date : null;

    public async Task<PlanForm> GetPlanFormAsync(long projectId, long? packageId, long? typeId, CancellationToken ct)
    {
        var package = packageId.HasValue ? await GetPlanWorkPackageAsync(projectId, packageId.Value, ct) : null;
        var payload = new Dictionary<string, object?>();
        if (typeId is > 0 && package is null)
            payload["_links"] = new { type = new { href = $"/api/v3/types/{Number(typeId.Value)}" } };
        var root = await RequestFormAsync(projectId, package?.Id, payload, ct);
        var embedded = Property(root, "_embedded");
        var schema = Property(embedded, "schema");
        var current = package ?? ReadPackage(Property(embedded, "payload"));
        var types = await FormOptionsAsync(schema, "type", "types", ct);
        var statuses = await FormOptionsAsync(schema, "status", "statuses", ct);
        var canAssign = CanWrite(schema, "assignee");
        IReadOnlyList<PlanOption> assignees = canAssign ? await GetAvailableAssigneesAsync(projectId, package?.Id, ct) : [];
        return new PlanForm(current, types, statuses, CanWrite(schema, "subject"), CanWrite(schema, "description"),
            CanWrite(schema, "startDate"), CanWrite(schema, "dueDate"), CanWrite(schema, "date"),
            CanWrite(schema, "percentageDone"), CanWrite(schema, "status"), canAssign, assignees, CanWrite(schema, "scheduleManually"));
    }

    public async Task<long> SaveWorkPackageAsync(long projectId, long? packageId, int? lockVersion, PlanChanges changes,
        CancellationToken ct)
    {
        var form = await GetPlanFormAsync(projectId, packageId, changes.TypeId, ct);
        var original = form.Package;
        if (packageId.HasValue && (lockVersion is null || lockVersion != original.LockVersion))
            throw Changed();
        if (!packageId.HasValue && changes.TypeId is long requestedType && requestedType != original.TypeId)
            throw new PlanRequestException(HttpStatusCode.UnprocessableEntity, "El tipo de paquete no está habilitado para este plan.");
        if (form.EditSubject && string.IsNullOrWhiteSpace(changes.Subject))
            throw new PlanRequestException(HttpStatusCode.UnprocessableEntity, "Indica un nombre para el paquete.");

        var payload = new Dictionary<string, object?>();
        var links = new Dictionary<string, object>();
        if (form.EditSubject && changes.Subject != original.Subject)
            payload["subject"] = changes.Subject;
        if (form.EditDescription && changes.Description != original.Description)
            payload["description"] = new { raw = changes.Description };
        if (!packageId.HasValue && (changes.TypeId ?? original.TypeId) is long typeId)
            links["type"] = new { href = $"/api/v3/types/{Number(typeId)}" };
        if (form.EditStatus && changes.StatusId is long statusId && statusId != original.StatusId)
        {
            if (!form.Statuses.Any(x => x.Id == statusId))
                throw new PlanRequestException(HttpStatusCode.UnprocessableEntity, "El estado seleccionado no está disponible para este paquete.");
            links["status"] = new { href = $"/api/v3/statuses/{Number(statusId)}" };
        }
        if (form.EditAssignee && changes.AssigneeId is long assigneeId && assigneeId != (original.AssigneeId ?? 0))
        {
            var assignee = form.Assignees.SingleOrDefault(x => x.Id == assigneeId);
            if (assigneeId != 0 && assignee?.Href is not { Length: > 0 })
                throw new PlanRequestException(HttpStatusCode.UnprocessableEntity, "Selecciona un responsable disponible en este plan.");
            links["assignee"] = new { href = assignee?.Href };
        }
        if (links.Count > 0) payload["_links"] = links;
        if (form.EditScheduling && changes.ScheduleManually.HasValue && changes.ScheduleManually != original.ScheduleManually)
            payload["scheduleManually"] = changes.ScheduleManually.Value;

        if (form.EditMilestoneDate)
            AddChangedDate(payload, "date", changes.StartDate, original.StartDate);
        else
        {
            if (form.EditStart)
                AddChangedDate(payload, "startDate", changes.StartDate, original.StartDate);
            if (form.EditDue)
                AddChangedDate(payload, "dueDate", changes.DueDate, original.DueDate);
        }
        if (form.EditProgress && changes.Progress is int progress && progress != original.Progress)
            payload["percentageDone"] = progress;

        if (packageId.HasValue)
        {
            if (payload.Count == 0) return packageId.Value;
            payload["lockVersion"] = lockVersion;
        }
        var review = await RequestFormAsync(projectId, packageId, payload, ct);
        RequireCommit(review);
        var result = packageId.HasValue
            ? await RequestAsync(HttpMethod.Patch, $"{PackagePath(packageId.Value)}?notify=false", payload, ct)
            : await RequestWorkspaceAsync(HttpMethod.Post, $"{WorkPackageCollection(projectId)}?notify=false", payload, ct);
        return Integer(result, "id") is > 0 and long savedId
            ? savedId
            : throw new JsonException("Missing saved work package identifier.");
    }

    public async Task DeleteWorkPackageAsync(long projectId, long packageId, int lockVersion, CancellationToken ct)
    {
        var package = await GetPlanWorkPackageAsync(projectId, packageId, ct);
        if (package.LockVersion != lockVersion) throw Changed();
        if (!package.CanDelete)
            throw new PlanRequestException(HttpStatusCode.Forbidden, "OpenProject no permite eliminar esta actividad.");
        if (package.HasChildren)
            throw new PlanRequestException(HttpStatusCode.UnprocessableEntity, "Reasigna las actividades hijas antes de eliminar esta actividad.");
        await RequestAsync(HttpMethod.Delete, PackagePath(packageId), null, ct);
    }

    private async Task<IReadOnlyList<PlanOption>> GetAvailableAssigneesAsync(long projectId, long? packageId, CancellationToken ct)
    {
        var path = packageId is long existing ? PackagePath(existing) : $"api/v3/workspaces/{Number(projectId)}";
        var result = await RequestWorkspaceAsync(HttpMethod.Get, $"{path}/available_assignees", null, ct);
        var elements = Property(Property(result, "_embedded"), "elements");
        if (elements.ValueKind != JsonValueKind.Array) return [];
        return elements.EnumerateArray()
            .Select(x =>
            {
                var href = AssigneeHref(LinkHref(x, "self"));
                var id = AssigneeId(href);
                var name = String(x, "name");
                if (name.Length == 0) name = $"{String(x, "firstName")} {String(x, "lastName")}".Trim();
                if (name.Length == 0) name = LinkTitle(x, "self");
                return new PlanOption(id ?? 0, name, href);
            })
            .Where(x => x.Id > 0 && x.Name.Length > 0)
            .DistinctBy(x => x.Id).OrderBy(x => x.Name).ToList();
    }

    private static string? AssigneeHref(string href) =>
        Regex.Match(href, @"/api/v3/(users|groups|placeholder_users)/[1-9][0-9]*$") is { Success: true } match ? match.Value : null;

    private static long? AssigneeId(string? href)
    {
        return href is not null && long.TryParse(href.AsSpan(href.LastIndexOf('/') + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? id : null;
    }

    private static void AddChangedDate(Dictionary<string, object?> payload, string property, DateOnly? value,
        DateOnly? original)
    {
        if (value != original)
            payload[property] = value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private Task<JsonElement> RequestFormAsync(long projectId, long? packageId, object payload, CancellationToken ct) =>
        packageId.HasValue
            ? RequestAsync(HttpMethod.Post, $"{PackagePath(packageId.Value)}/form", payload, ct)
            : RequestWorkspaceAsync(HttpMethod.Post, $"{WorkPackageCollection(projectId)}/form", payload, ct);

    private static string WorkPackageCollection(long projectId) => $"api/v3/workspaces/{Number(projectId)}/work_packages";
    private static string PackagePath(long packageId) => $"api/v3/work_packages/{Number(packageId)}";

    private async Task<JsonElement> RequestWorkspaceAsync(HttpMethod method, string path, object? payload, CancellationToken ct)
    {
        try
        {
            return await RequestAsync(method, path, payload, ct);
        }
        catch (PlanRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound && path.Contains("/workspaces/", StringComparison.Ordinal))
        {
            // Earlier self-hosted versions expose the collection under /projects.
            return await RequestAsync(method, path.Replace("/workspaces/", "/projects/", StringComparison.Ordinal), payload, ct);
        }
    }

    private async Task<JsonElement> RequestAsync(HttpMethod method, string path, object? payload, CancellationToken ct)
    {
        var canonical = OpenProjectBase ?? throw new InvalidOperationException("Configura el servidor de OpenProject.");
        var root = OpenProjectApiBase ?? throw new InvalidOperationException("URL de API de OpenProject no válida.");
        var token = _configuration["Projects:OpenProject:ApiKey"];
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException("Falta configurar la clave de OpenProject.");
        using var client = _clients.CreateClient("project-schedule");
        client.Timeout = TimeSpan.FromSeconds(8);
        client.MaxResponseContentBufferSize = 1024 * 1024;
        using var request = new HttpRequestMessage(method, new Uri(root, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/hal+json"));
        if (payload is not null) request.Content = JsonContent.Create(payload);
        if (root.Scheme == Uri.UriSchemeHttp)
        {
            request.Headers.Host = canonical.Authority;
            request.Headers.Add("X-Forwarded-Host", canonical.Authority);
            request.Headers.Add("X-Forwarded-Proto", "https");
        }

        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.Conflict) throw Changed();
            throw new PlanRequestException(response.StatusCode, response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                    "La cuenta de integración de OpenProject no tiene permiso para esta operación.",
                HttpStatusCode.NotFound => "OpenProject no encuentra el recurso o la cuenta de integración no tiene acceso.",
                HttpStatusCode.UnprocessableEntity or HttpStatusCode.BadRequest =>
                    "OpenProject no aceptó los datos. Revisa las fechas, el estado y los requisitos del tipo de paquete.",
                _ => "OpenProject no está disponible en este momento."
            });
        }
        if (response.StatusCode == HttpStatusCode.NoContent) return default;
        await using var content = await response.Content.ReadAsStreamAsync(ct);
        using var json = await JsonDocument.ParseAsync(content, cancellationToken: ct);
        return json.RootElement.Clone();
    }

    private async Task<IReadOnlyList<PlanOption>> FormOptionsAsync(JsonElement schema, string field, string collection,
        CancellationToken ct)
    {
        var details = Property(schema, field);
        var allowed = Property(Property(details, "_embedded"), "allowedValues");
        if (allowed.ValueKind != JsonValueKind.Array)
            allowed = Property(Property(details, "_links"), "allowedValues");
        if (allowed.ValueKind == JsonValueKind.Object)
        {
            var link = String(allowed, "href");
            var apiPath = AllowedCollectionPath(link, collection);
            if (apiPath is null) return [];
            var data = await RequestAsync(HttpMethod.Get, apiPath, null, ct);
            allowed = Property(Property(data, "_embedded"), "elements");
        }
        if (allowed.ValueKind != JsonValueKind.Array) return [];
        return allowed.EnumerateArray()
            .Select(x => new PlanOption(Integer(x, "id") ?? LinkedId(String(x, "href"), collection) ?? 0,
                String(x, "name") is { Length: > 0 } name ? name : String(x, "title")))
            .Where(x => x.Id > 0 && x.Name.Length > 0).DistinctBy(x => x.Id).ToList();
    }

    private string? AllowedCollectionPath(string href, string collection)
    {
        if (OpenProjectBase is not { } canonical || !Uri.TryCreate(canonical, href, out var link)
            || link.Scheme != canonical.Scheme || link.Authority != canonical.Authority || link.UserInfo.Length != 0)
            return null;
        var path = link.AbsolutePath;
        var prefix = path.IndexOf("/api/v3/", StringComparison.Ordinal);
        if (prefix < 0) return null;
        var relative = path[(prefix + 1)..];
        if (relative != $"api/v3/{collection}"
            && !(collection == "types" && Regex.IsMatch(relative, @"^api/v3/(projects|workspaces)/[1-9][0-9]*/types$")))
            return null;
        return relative + link.Query;
    }

    private static void RequireCommit(JsonElement form)
    {
        var errors = Property(Property(form, "_embedded"), "validationErrors");
        if (errors.ValueKind == JsonValueKind.Object && errors.EnumerateObject().Any())
        {
            var fields = errors.EnumerateObject().Select(x => x.Name switch
            {
                "subject" => "nombre",
                "name" => "nombre",
                "identifier" => "identificador",
                "description" => "descripción",
                "startDate" => "inicio",
                "dueDate" => "fin",
                "date" => "fecha",
                "status" => "estado",
                "assignee" => "responsable",
                "scheduleManually" => "modo de programación",
                "type" => "tipo",
                "percentageDone" => "avance",
                _ => "campo requerido en OpenProject"
            }).Distinct();
            throw new PlanRequestException(HttpStatusCode.UnprocessableEntity,
                $"Revisa los datos que solicita OpenProject ({string.Join(", ", fields)}).");
        }
    }

    private static bool CanWrite(JsonElement schema, string property) =>
        Property(Property(schema, property), "writable").ValueKind == JsonValueKind.True;

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static long? Integer(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number)
            ? number : null;

    private static long? LinkedId(string href, string collection)
    {
        var segments = href.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 4 && segments[^4] == "api" && segments[^3] == "v3" && segments[^2] == collection
            && long.TryParse(segments[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id : null;
    }

    private static string LinkHref(JsonElement item, string field)
    {
        var link = Property(Property(item, "_links"), field);
        return link.ValueKind == JsonValueKind.Object ? String(link, "href") : "";
    }

    private static string DateField(JsonElement item, string field)
    {
        var date = String(item, field);
        return date.Length == 0 ? String(item, "date") : date;
    }

    private static DateOnly? ParseDate(string value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : null;

    private static int? Percentage(JsonElement item) => Integer(item, "percentageDone") is >= 0 and <= 100 and long value
        ? (int)value : null;

    private static PlanProject ReadProject(JsonElement item)
    {
        if (String(item, "_type") != "Project" || Integer(item, "id") is not (> 0 and long id))
            throw new PlanRequestException(HttpStatusCode.UnprocessableEntity, "Selecciona un proyecto válido de OpenProject.");
        return new PlanProject(id, String(item, "name"), String(item, "identifier"));
    }

    private static PlanWorkPackage ReadPackage(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) throw new JsonException("Missing work package.");
        var project = LinkHref(item, "project");
        var id = Integer(item, "id") ?? 0;
        return new PlanWorkPackage(id,
            LinkedId(project, "projects") ?? LinkedId(project, "workspaces") ?? 0,
            Integer(item, "lockVersion") is >= 0 and <= int.MaxValue and long revision ? (int)revision : null,
            String(item, "subject"), String(Property(item, "description"), "raw"),
            ParseDate(DateField(item, "startDate")), ParseDate(DateField(item, "dueDate")),
            LinkedId(LinkHref(item, "type"), "types"), LinkTitle(item, "type"),
            LinkedId(LinkHref(item, "status"), "statuses"), LinkTitle(item, "status"),
            LinkTitle(item, "assignee"), Percentage(item), AssigneeId(AssigneeHref(LinkHref(item, "assignee"))),
            id > 0 && LinkedId(LinkHref(item, "delete"), "work_packages") == id,
            Property(Property(item, "_links"), "children") is { ValueKind: JsonValueKind.Array } children && children.GetArrayLength() > 0,
            LinkedId(LinkHref(item, "parent"), "work_packages"),
            id > 0 && LinkHref(item, "addRelation").EndsWith($"/api/v3/work_packages/{Number(id)}/relations", StringComparison.Ordinal),
            Property(item, "scheduleManually").ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null });
    }

    private static PlanRequestException Changed() =>
        new(HttpStatusCode.Conflict, "El paquete cambió en OpenProject. Carga la versión actual antes de continuar.");

    public sealed class PlanRequestException(HttpStatusCode status, string message) : HttpRequestException(message, null, status);
    public sealed record PlanProject(long Id, string Name, string Identifier);
    public sealed record PlanOption(long Id, string Name, string? Href = null);
    public sealed record PlanActivity(DateTimeOffset? CreatedAt, long? Version, string Author, string Comment,
        IReadOnlyList<string> Changes, bool Internal);
    public sealed record PlanWorkPackage(long Id, long ProjectId, int? LockVersion, string Subject, string Description,
        DateOnly? StartDate, DateOnly? DueDate, long? TypeId, string Type, long? StatusId, string Status,
        string Assignee, int? Progress, long? AssigneeId, bool CanDelete, bool HasChildren, long? ParentId,
        bool CanAddRelation, bool? ScheduleManually);
    public sealed record PlanForm(PlanWorkPackage Package, IReadOnlyList<PlanOption> Types, IReadOnlyList<PlanOption> Statuses,
        bool EditSubject, bool EditDescription, bool EditStart, bool EditDue, bool EditMilestoneDate, bool EditProgress, bool EditStatus,
        bool EditAssignee, IReadOnlyList<PlanOption> Assignees, bool EditScheduling);
    public sealed record PlanChanges(string Subject, string Description, DateOnly? StartDate, DateOnly? DueDate,
        long? TypeId, long? StatusId, int? Progress, long? AssigneeId = null, bool? ScheduleManually = null);
}
