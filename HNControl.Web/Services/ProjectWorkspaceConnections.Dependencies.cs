using System.Net;
using System.Text.Json;

namespace HNControl.Web.Services;

public sealed partial class ProjectWorkspaceConnections
{
    public sealed record PlanDependency(long Id, long PredecessorId, long SuccessorId, int Lag, bool CanEdit, bool CanRemove)
    {
        public long OtherPackage(long packageId) => packageId == SuccessorId ? PredecessorId : SuccessorId;
    }

    internal async Task<IReadOnlyList<PlanDependency>> GetPlanDependenciesAsync(PlanWorkPackage package, CancellationToken ct)
    {
        var filters = JsonSerializer.Serialize(new[] { new { involved = new { @operator = "=", values = new[] { Number(package.Id) } } } });
        var reply = await RequestAsync(HttpMethod.Get, $"api/v3/relations?filters={Uri.EscapeDataString(filters)}", null, ct);
        var elements = Property(Property(reply, "_embedded"), "elements");
        if (elements.ValueKind != JsonValueKind.Array) throw new JsonException("Missing relation collection.");
        return elements.EnumerateArray().Select(ReadDependency).OfType<PlanDependency>()
            .Where(relation => relation.PredecessorId == package.Id || relation.SuccessorId == package.Id).ToList();
    }

    internal async Task CreateDependencyAsync(long projectId, long successorId, long predecessorId, int lag, CancellationToken ct)
    {
        if (successorId <= 0 || predecessorId <= 0 || successorId == predecessorId || lag < 0)
            throw new PlanRequestException(HttpStatusCode.UnprocessableEntity, "Selecciona otra actividad del plan y una espera válida.");
        var successor = await GetPlanWorkPackageAsync(projectId, successorId, ct);
        if (!successor.CanAddRelation)
            throw new PlanRequestException(HttpStatusCode.Forbidden, "OpenProject no permite agregar dependencias a esta actividad.");
        var predecessor = await GetPlanWorkPackageAsync(projectId, predecessorId, ct);
        if (successor.ParentId == predecessorId || predecessor.ParentId == successorId)
            throw new PlanRequestException(HttpStatusCode.UnprocessableEntity, "La relación entre una actividad padre y sus hijas se administra en la jerarquía de OpenProject.");
        if ((await GetPlanDependenciesAsync(successor, ct)).Any(x => x.PredecessorId == predecessorId && x.SuccessorId == successorId))
            return;

        try
        {
            await RequestAsync(HttpMethod.Post, $"{PackagePath(successorId)}/relations",
                new { type = "follows", lag, _links = new { to = new { href = $"/{PackagePath(predecessorId)}" } } }, ct);
        }
        catch (PlanRequestException ex) when (ex.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict)
        {
            if ((await GetPlanDependenciesAsync(successor, ct)).Any(x => x.PredecessorId == predecessorId && x.SuccessorId == successorId))
                return;
            throw new PlanRequestException(ex.StatusCode!.Value, "OpenProject rechazó la dependencia. Revisa las fechas y las relaciones existentes para evitar ciclos.");
        }
    }

    internal async Task ChangeDependencyAsync(long projectId, long packageId, long relationId, int originalLag, int? newLag,
        CancellationToken ct)
    {
        if (relationId <= 0 || originalLag < 0 || newLag < 0)
            throw new PlanRequestException(HttpStatusCode.UnprocessableEntity, "Revisa la dependencia y los días de espera.");
        var package = await GetPlanWorkPackageAsync(projectId, packageId, ct);
        var path = $"api/v3/relations/{Number(relationId)}";
        var relation = ReadDependency(await RequestAsync(HttpMethod.Get, path, null, ct));
        if (relation == null || relation.Id != relationId || (relation.PredecessorId != packageId && relation.SuccessorId != packageId))
            throw new PlanRequestException(HttpStatusCode.NotFound, "La dependencia no pertenece a esta actividad.");
        await GetPlanWorkPackageAsync(projectId, relation.OtherPackage(packageId), ct);
        if (relation.Lag != originalLag)
            throw new PlanRequestException(HttpStatusCode.Conflict, "La dependencia cambió en OpenProject. Revisa los días vigentes.");
        if (newLag.HasValue ? !relation.CanEdit : !relation.CanRemove)
            throw new PlanRequestException(HttpStatusCode.Forbidden, "OpenProject no permite cambiar esta dependencia.");
        if (newLag.HasValue)
        {
            if (newLag.Value != relation.Lag)
                await RequestAsync(HttpMethod.Patch, path, new { lag = newLag.Value }, ct);
        }
        else await RequestAsync(HttpMethod.Delete, path, null, ct);
    }

    private static PlanDependency? ReadDependency(JsonElement item)
    {
        var type = String(item, "type");
        if (type is not ("precedes" or "follows") || Integer(item, "id") is not (> 0 and long id)
            || LinkedId(LinkHref(item, "from"), "work_packages") is not long from
            || LinkedId(LinkHref(item, "to"), "work_packages") is not long to || from == to)
            return null;
        var lag = Integer(item, "lag") is >= 0 and <= int.MaxValue and long days ? (int)days : 0;
        return new PlanDependency(id, type == "precedes" ? from : to, type == "precedes" ? to : from, lag,
            LinkedId(LinkHref(item, "updateImmediately"), "relations") == id, LinkedId(LinkHref(item, "delete"), "relations") == id);
    }
}
