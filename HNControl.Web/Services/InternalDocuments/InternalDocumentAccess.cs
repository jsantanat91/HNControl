using System.Security.Claims;
using HNControl.Web.Models;

namespace HNControl.Web.Services.InternalDocuments;

public sealed class InternalDocumentAccess(IActionAccessService actions)
{
    private static readonly HashSet<string> Empty = new(StringComparer.OrdinalIgnoreCase);
    public static string Permission(InternalDocumentLibrary library, string operation) => $"InternalDocuments.{library}.{operation}";

    public async Task<InternalDocumentPermissions> ForAsync(ClaimsPrincipal user, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (user.Identity?.IsAuthenticated != true) return new(false, Empty);
        if (AppRoles.IsGlobalAdmin(user)) return new(true, Empty);
        return new(false, await actions.GetAllowedActionsAsync(user));
    }
}

public sealed class InternalDocumentPermissions(bool admin, IReadOnlySet<string> actions)
{
    public InternalDocumentLibrary[] Libraries => Enum.GetValues<InternalDocumentLibrary>().Where(CanView).ToArray();
    public bool CanView(InternalDocumentLibrary library) => Enum.IsDefined(library) &&
        (admin || actions.Contains(InternalDocumentAccess.Permission(library, "View")));
    public bool CanEdit(InternalDocumentLibrary library) => CanView(library) &&
        (admin || actions.Contains(InternalDocumentAccess.Permission(library, "Edit")));
    public bool CanApprove(InternalDocumentLibrary library) => CanView(library) &&
        (admin || actions.Contains(InternalDocumentAccess.Permission(library, "Approve")));
    public bool CanReview(InternalDocumentLibrary library) => CanEdit(library) || CanApprove(library);
}
