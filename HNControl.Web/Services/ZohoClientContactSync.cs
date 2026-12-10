using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using HNControl.Web.Data;
using HNControl.Web.Models;
using Microsoft.EntityFrameworkCore;
using static HNControl.Web.Services.ZohoBooksEstimates;

namespace HNControl.Web.Services;

public sealed class ZohoClientContactSync(ApplicationDbContext db, IActionAccessService actions, ZohoBooksEstimates zoho)
{
    private DbSet<ZohoClientBinding> Bindings => db.Set<ZohoClientBinding>();
    public sealed record Change(string Field, string Before, string After);
    public sealed record Review(Guid ClientId, string ClientName, string OrganizationId, string? ContactId, string? ContactName,
        bool Provisional, string Mode, string Signature, IReadOnlyList<Change> Changes);
    private sealed record Plan(Client Client, ZohoBooksCredentials Connection, ZohoClientBinding? Binding, ContactSyncProfile? Profile,
        ContactSyncTarget? Contact, string Marker, string? Email, Review Review);

    public async Task<Review> PrepareAsync(ClaimsPrincipal user, Guid clientId, CancellationToken ct) =>
        (await PlanAsync(user, clientId, ct)).Review;

    public async Task<bool> CanManageAsync(ClaimsPrincipal user, Client client, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return client.IsActive && !client.IsTemporaryLead && await HasSyncPermissionAsync(user) && (AppRoles.IsGlobalAdmin(user) ||
            await actions.HasActionAsync(user, AppActions.ClientsView) ||
            (await actions.HasActionAsync(user, AppActions.ClientsViewOwn) &&
                user.FindFirstValue(ClaimTypes.NameIdentifier) is { Length: > 0 } employee &&
                string.Equals(client.OwnerUserId, employee, StringComparison.OrdinalIgnoreCase)));
    }

    public async Task<string> ApplyAsync(ClaimsPrincipal user, Guid clientId, string? signature, bool confirmed, CancellationToken ct)
    {
        if (!confirmed || string.IsNullOrEmpty(signature))
            throw new InvalidOperationException("Revisa los datos y confirma la sincronización para continuar.");
        var plan = await PlanAsync(user, clientId, ct);
        if (plan.Review.Signature != signature)
            throw new InvalidOperationException("Cambió la ficha o el contacto de Zoho. Revisa otra vez los datos antes de confirmar.");
        var actor = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(actor) || actor.Length > 64) throw new UnauthorizedAccessException();
        if (plan.Review.Mode == "pending")
            throw new InvalidOperationException("La creación anterior sigue sin confirmarse. Vuelve a revisar el contacto en Zoho Books.");

        if (plan.Contact == null)
        {
            var reserved = await UpdateBindingAsync(plan, null, plan.Profile == null, actor, reserve: true, ct);
            try
            {
                var id = await zoho.CreateContactForSyncAsync(plan.Connection, plan.Client, plan.Profile, plan.Marker, plan.Email, ct);
                var created = await zoho.ReadContactForSyncAsync(plan.Connection, id, ct);
                if (!HasContactMarker(created.DisplayName, plan.Marker))
                    throw new ZohoMutationException("Zoho recibió la creación. Vuelve a revisar la ficha para recuperar el contacto.", true);
                if (plan.Profile != null)
                {
                    RequireContactForSync(created, plan.Profile);
                    if (Changes(created, plan.Profile).Count != 0)
                        throw new ZohoMutationException("El contacto se creó. Vuelve a revisar la ficha para confirmar sus datos fiscales.", true);
                }
                else RequireProvisionalContact(created, plan.Marker);
                await CheckOtherOwnerAsync(plan.Client.Id, plan.Connection, id, ct);
                await UpdateBindingAsync(plan with { Binding = reserved }, id, plan.Profile == null, actor, reserve: false, ct);
                return plan.Profile == null ? "Contacto individual preliminar creado y vinculado." : "Contacto fiscal creado y vinculado en Zoho Books.";
            }
            catch (ZohoMutationException ex) when (!ex.MayHaveSucceeded)
            {
                reserved.CreationAttemptedAt = null;
                reserved.UpdatedAt = AppTimeSafe(reserved.UpdatedAt);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                await db.SaveChangesAsync(deadline.Token);
                throw;
            }
        }

        var contact = plan.Contact;
        var upgrade = plan.Review.Mode == "upgrade";
        if (plan.Profile != null && plan.Review.Changes.Count != 0)
        {
            var current = await zoho.ReadContactForSyncAsync(plan.Connection, contact.Id, ct);
            if (TargetSignature(current) != TargetSignature(contact))
                throw new InvalidOperationException("El contacto cambió en Zoho Books. Revisa la información vigente.");
            await zoho.WriteContactFiscalProfileAsync(plan.Connection, current, plan.Profile, upgrade, plan.Marker, ct);
            var saved = await zoho.ReadContactForSyncAsync(plan.Connection, contact.Id, ct);
            RequireContactForSync(saved, plan.Profile);
            if (Changes(saved, plan.Profile).Count != 0)
                throw new ZohoMutationException("Zoho Books recibió el cambio. Revisa su ficha para confirmar los datos fiscales antes de continuar.", true);
        }
        await UpdateBindingAsync(plan, contact.Id, plan.Profile == null, actor, reserve: false, ct);
        return plan.Review.Changes.Count > 0 ? "Datos fiscales sincronizados en Zoho Books."
            : "El contacto de Zoho Books quedó vinculado con los datos vigentes.";
    }

    internal async Task<ZohoCustomerAccount> GetVerifiedBoundCustomerAsync(Guid clientId, CancellationToken ct)
    {
        var client = await db.Clients.AsNoTracking().SingleOrDefaultAsync(x => x.Id == clientId && x.IsActive && !x.IsTemporaryLead, ct)
            ?? throw new InvalidOperationException("Selecciona un cliente activo.");
        var settings = await zoho.GetInvoiceConnectionAsync(ct);
        var binding = await FindBindingAsync(clientId, settings, ct);
        if (binding?.ContactId is not { } contactId)
            throw new InvalidOperationException("Sincroniza el cliente con Zoho Books para usar su cuenta individual.");
        var rfc = ValidOwnRfc(client.Rfc);
        if (rfc.Length == 0 && !CanUseContactPreliminaryRfc(client.Rfc))
            throw new InvalidOperationException("El RFC de HN Control requiere revisión antes de usar el vínculo.");
        if (rfc.Length == 0 && !binding.IsProvisional || rfc.Length != 0 && binding.IsProvisional)
            throw new InvalidOperationException("Vuelve a sincronizar el cliente con Zoho Books tras actualizar su ficha fiscal.");
        if (rfc.Length != 0) await EnsureLocalRfcAsync(client.Id, rfc, ct);
        var target = await zoho.ReadContactForSyncAsync(settings, contactId, ct);
        if (rfc.Length == 0) RequireProvisionalContact(target, MarkerFor(clientId));
        else if (target.Rfc != rfc || target.Generic || !target.Active)
            throw new InvalidOperationException("El contacto vinculado de Zoho Books ya no corresponde al RFC del cliente.");
        await CheckOtherOwnerAsync(client.Id, settings, contactId, ct);
        return await zoho.ReadBoundCustomerAsync(settings, contactId, rfc.Length == 0 ? null : rfc, binding.Marker, ct);
    }

    private async Task<Plan> PlanAsync(ClaimsPrincipal user, Guid id, CancellationToken ct)
    {
        if (!await HasSyncPermissionAsync(user)) throw new UnauthorizedAccessException();
        var client = await db.Clients.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException();
        if (!await CanManageAsync(user, client, ct)) throw new UnauthorizedAccessException();
        if (!client.IsActive || string.IsNullOrWhiteSpace(client.Name) || client.Name.Any(char.IsControl) || IsGenericContactName(client.Name))
            throw new InvalidOperationException("Selecciona un cliente individual activo de HN Control.");
        var pendingFiscal = CanUseContactPreliminaryRfc(client.Rfc);
        var profile = pendingFiscal ? null : ReadContactSyncProfile(client);
        if (profile != null) await EnsureLocalRfcAsync(client.Id, profile.Rfc, ct);
        var settings = await zoho.GetInvoiceConnectionAsync(ct);
        var marker = MarkerFor(id);
        var binding = await FindBindingAsync(id, settings, ct);
        if (binding == null && await Bindings.AnyAsync(x => x.ClientId == id, ct))
            throw new InvalidOperationException("El cliente ya tiene un vínculo maestro en otra organización de Zoho Books. Conecta su organización original.");
        if (binding?.Marker is { } recorded && recorded != marker)
            throw new InvalidOperationException("La referencia del vínculo maestro requiere revisión.");
        if (binding?.ContactId != null && !binding.IsProvisional && profile == null)
            throw new InvalidOperationException("Conserva el RFC propio de la cuenta ya vinculada y completa su ficha fiscal.");

        var email = new[] { ClientCommunicationTemplates.Recipient(client), client.BillingEmail, client.Email }
            .Select(x => x?.Trim()).FirstOrDefault(ProjectStakeholder.IsValidEmail);
        var current = binding?.ContactId is { } currentId ? await zoho.ReadContactForSyncAsync(settings, currentId, ct) : null;
        ContactCatalogResult catalog;
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(35));
            try { catalog = await zoho.InspectContactCatalogAsync(settings, profile, marker, client.Name, email, current, deadline.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new InvalidOperationException("La revisión de contactos de Zoho superó el tiempo disponible. Intenta nuevamente.");
            }
        }
        var pending = binding is { ContactId: null, CreationAttemptedAt: not null };
        if (binding == null && catalog.MarkerId != null)
            throw new InvalidOperationException("Zoho Books ya contiene esa referencia. Revisa el vínculo antes de continuar.");
        var targetId = current?.Id ?? (binding?.Marker != null ? catalog.MarkerId : null) ?? (pending ? null : catalog.FiscalId);
        if (targetId == null && !pending && catalog.Ambiguous)
            throw new InvalidOperationException("Zoho Books tiene otro contacto con ese nombre o correo. Verifica su RFC o resuelve la coincidencia en Zoho antes de crear uno.");
        var target = current ?? (targetId == null ? null : await zoho.ReadContactForSyncAsync(settings, targetId, ct));
        var upgrade = false;
        if (target != null)
        {
            await CheckOtherOwnerAsync(id, settings, target.Id, ct);
            if (profile == null)
                RequireProvisionalContact(target, marker);
            else if (binding?.IsProvisional == true && target.Rfc != profile.Rfc)
            {
                RequireProvisionalContact(target, marker);
                upgrade = true;
            }
            else RequireContactForSync(target, profile);
        }
        var changes = target == null
            ? pending ? [] : CreationFields(client, profile, email)
            : profile == null ? [] : Changes(target, profile);
        var mode = target == null ? pending ? "pending" : "create" : upgrade ? "upgrade" : changes.Count != 0 ? "update" : "link";
        var signature = Hash(new { id, client.Name, client.Type, client.Rfc, settings.OrganizationId, settings.DataCenter, settings.Revision,
            Profile = profile, Email = email, Existing = binding?.UpdatedAt.Ticks, Target = target == null ? null : TargetSignature(target), mode });
        return new(client, settings, binding, profile, target, marker, email,
            new(id, client.Name, settings.OrganizationId, target?.Id, target?.DisplayName, profile == null, mode, signature, changes));
    }

    private async Task<bool> HasSyncPermissionAsync(ClaimsPrincipal user) => user.Identity?.IsAuthenticated == true &&
        (AppRoles.IsGlobalAdmin(user) || (await actions.HasActionAsync(user, AppActions.ClientsEdit) &&
            await actions.HasActionAsync(user, AppActions.BillingViewAll)));

    private async Task<ZohoClientBinding> UpdateBindingAsync(Plan plan, string? contactId, bool provisional, string actor, bool reserve, CancellationToken ct)
    {
        var row = await Bindings.SingleOrDefaultAsync(x => x.ClientId == plan.Client.Id && x.OrganizationId == plan.Connection.OrganizationId &&
            x.DataCenter == plan.Connection.DataCenter, ct);
        if (row?.UpdatedAt != plan.Binding?.UpdatedAt || row?.ContactId is { } existing && existing != contactId)
            throw new InvalidOperationException("Otra sesión cambió el vínculo del cliente. Vuelve a revisar la ficha.");
        if (row == null)
            Bindings.Add(row = new() { ClientId = plan.Client.Id, OrganizationId = plan.Connection.OrganizationId, DataCenter = plan.Connection.DataCenter });
        if (!reserve && row.ContactId == contactId && row.IsProvisional == provisional && row.UpdatedAt != default) return row;
        row.ContactId = contactId;
        row.IsProvisional = provisional;
        row.Marker = reserve ? plan.Marker : row.Marker;
        if (reserve) row.CreationAttemptedAt = DateTime.UtcNow;
        row.UpdatedByUserId = actor;
        row.UpdatedAt = AppTimeSafe(row.UpdatedAt);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex)
        {
            throw new InvalidOperationException("Otra sesión actualizó el vínculo del cliente. Vuelve a consultar Zoho Books.", ex);
        }
        return row;
    }

    private Task<ZohoClientBinding?> FindBindingAsync(Guid id, ZohoBooksCredentials settings, CancellationToken ct) =>
        Bindings.AsNoTracking().SingleOrDefaultAsync(x => x.ClientId == id && x.OrganizationId == settings.OrganizationId && x.DataCenter == settings.DataCenter, ct);

    private async Task CheckOtherOwnerAsync(Guid clientId, ZohoBooksCredentials settings, string contactId, CancellationToken ct)
    {
        var org = settings.OrganizationId;
        var dc = settings.DataCenter;
        if (await Bindings.AnyAsync(x => x.ClientId != clientId && x.OrganizationId == org && x.DataCenter == dc && x.ContactId == contactId, ct) ||
            await db.SolutionProposals.AnyAsync(x => x.ClientId != clientId && x.ZohoOrganizationId == org && x.ZohoDataCenter == dc && x.ZohoCustomerId == contactId, ct) ||
            await db.Set<ZohoInvoiceDraftOperation>().AnyAsync(x => x.ClientId != clientId && x.OrganizationId == org && x.DataCenter == dc &&
                x.CustomerId == contactId && x.Status == ZohoInvoiceDraftOperation.Confirmed, ct) ||
            await db.Set<ZohoRecurringInvoiceOperation>().AnyAsync(x => x.ClientId != clientId && x.OrganizationId == org && x.DataCenter == dc &&
                x.CustomerId == contactId && x.RecurringInvoiceId != null, ct))
            throw new InvalidOperationException("Ese contacto ya está asociado a otro cliente de HN Control. Revisa el vínculo antes de continuar.");
    }

    private async Task EnsureLocalRfcAsync(Guid id, string rfc, CancellationToken ct)
    {
        var identifiers = await db.Clients.AsNoTracking().Where(x => x.Id != id && x.Rfc != null && x.Rfc != "")
            .Select(x => x.Rfc).ToListAsync(ct);
        if (identifiers.Any(value => ValidOwnRfc(value) == rfc))
            throw new InvalidOperationException("Más de una ficha de HN Control tiene ese RFC. Resuelve la duplicidad antes de sincronizar.");
    }

    private static List<Change> Changes(ContactSyncTarget target, ContactSyncProfile profile)
    {
        var changes = new List<Change>();
        if (target.Rfc != profile.Rfc) changes.Add(new("RFC", "Provisional", profile.Rfc));
        if (target.TaxTreatment == "non_mexico") changes.Add(new("Tratamiento de Zoho", "Extranjero preliminar", "México nacional"));
        if (target.FiscalName != profile.LegalName) changes.Add(new("Nombre fiscal", target.FiscalName, profile.LegalName));
        if (!SameContactRegime(target, profile)) changes.Add(new("Régimen", target.TaxRegime, profile.RegimeCode));
        if (target.PostalCode != profile.PostalCode) changes.Add(new("Código postal", target.PostalCode, profile.PostalCode));
        return changes;
    }

    private static List<Change> CreationFields(Client client, ContactSyncProfile? profile, string? email)
    {
        var result = new List<Change> { new("Nombre", "", profile?.LegalName ?? client.Name.Trim()) };
        if (profile != null)
        {
            result.Add(new("RFC propio", "", profile.Rfc));
            result.Add(new("Régimen fiscal", "", profile.RegimeCode));
            result.Add(new("Código postal fiscal", "", profile.PostalCode));
        }
        else
        {
            var foreign = LevantamientoSurveyService.NormalizeId(client.Rfc) == ForeignProvisionalContactRfc;
            result.Add(new("Tratamiento preliminar", "", foreign ? "Extranjero con RFC genérico" : "México con RFC genérico"));
        }
        if (email != null) result.Add(new("Correo del contacto principal", "", email));
        return result;
    }

    private static string MarkerFor(Guid id) => $"HN-{id:N}";
    private static string Hash<T>(T snapshot) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(snapshot)));
    private static string TargetSignature(ContactSyncTarget target) => Hash(target);
    private static DateTime AppTimeSafe(DateTime before)
    {
        var now = DateTime.UtcNow;
        return now <= before ? before.AddTicks(10) : now;
    }
}
