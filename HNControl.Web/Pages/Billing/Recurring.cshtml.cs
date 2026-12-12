using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Pages.Billing;

[Authorize(Policy = "EmployeeOnly")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class RecurringModel(ApplicationDbContext db, IActionAccessService actions, ZohoBooksEstimates zoho) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid? ClientId { get; set; }
    [BindProperty(SupportsGet = true)] public string? InvoiceId { get; set; }
    [BindProperty(SupportsGet = true)] public string? CustomerId { get; set; }
    [BindProperty(SupportsGet = true), StringLength(100)] public string? Search { get; set; }
    [BindProperty(SupportsGet = true)] public string? Key { get; set; }
    [BindProperty] public MonthlyInvoiceInput Input { get; set; } = new();

    public IReadOnlyList<Client> Clients { get; private set; } = [];
    public Client? SelectedClient { get; private set; }
    public IReadOnlyList<ZohoEstimateCustomer> CustomerMatches { get; private set; } = [];
    public ZohoEstimateCustomer? Customer { get; private set; }
    public IReadOnlyList<string> Recipients { get; private set; } = [];
    public IReadOnlyList<ZohoInvoiceTax> Taxes { get; private set; } = [];
    public IReadOnlyList<ZohoRecurringInvoiceOperation> RecentProfiles { get; private set; } = [];
    public ZohoRecurringInvoiceOperation? Operation { get; private set; }
    public ZohoRecurringProfile? Profile { get; private set; }
    public string? SourceNumber { get; private set; }
    public string? Error { get; private set; }
    public bool Ready { get; private set; }
    public DateOnly MinimumStart => DateOnly.FromDateTime(AppTime.Today).AddDays(1);

    public static IReadOnlyDictionary<string, (string ZohoKey, string Label)> CfdiUses => ZohoBooksEstimates.InvoiceCfdiUses;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await CanManageAsync()) return Forbid();
        if (!ModelState.IsValid || InvoiceId is not null && !ZohoBooksCredentials.IsNumericId(InvoiceId)
            || CustomerId is not null && !ZohoBooksCredentials.IsNumericId(CustomerId)) return BadRequest();
        try
        {
            var connection = await zoho.GetRecurringConnectionAsync(ct);
            if (Key is not null)
            {
                if (Key.Length != 64 || !Key.All(char.IsAsciiHexDigit)) return NotFound();
                Operation = await db.ZohoRecurringInvoiceOperations.SingleOrDefaultAsync(x => x.RequestKey == Key.ToUpperInvariant(), ct);
                if (Operation is null) return NotFound();
                await LoadProfileAsync(Operation, ct);
                return Page();
            }

            ZohoRecurringSource? source = null;
            if (InvoiceId is { } invoiceId)
            {
                var requestedProfile = await db.ZohoRecurringInvoiceOperations.AsNoTracking().FirstOrDefaultAsync(x =>
                    x.OrganizationId == connection.OrganizationId && x.DataCenter == connection.DataCenter && x.SourceInvoiceId == invoiceId, ct);
                if (requestedProfile is not null) return RedirectToPage(new { key = requestedProfile.RequestKey });
                source = await zoho.ReadRecurringSourceAsync(invoiceId, ct);
                SourceNumber = source.Number;
                if (source.ExistingProfileId.Length > 0)
                {
                    Profile = await zoho.GetRecurringProfileAsync(source.ExistingProfileId, source.Account.Customer.Id,
                        source.Account.Connection.OrganizationId, source.Account.Connection.DataCenter, ct);
                    return Page();
                }
            }
            await LoadFormAsync(connection, source, populateInput: true, ct);
        }
        catch (InvalidOperationException ex) { Error = ex.Message; }
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!await CanManageAsync()) return Forbid();
        if (ClientId is null || !ZohoBooksCredentials.IsNumericId(CustomerId)
            || InvoiceId is not null && !ZohoBooksCredentials.IsNumericId(InvoiceId)) return BadRequest();

        try
        {
            var connection = await zoho.GetRecurringConnectionAsync(ct);
            if (Input.OrganizationId != connection.OrganizationId || Input.DataCenter != connection.DataCenter)
                throw new InvalidOperationException("La conexión con Zoho cambió. Vuelve a abrir el formulario para usar la organización correcta.");
            var source = InvoiceId is { } invoiceId ? await zoho.ReadRecurringSourceAsync(invoiceId, ct) : null;
            if (source is { ExistingProfileId.Length: > 0 })
                return RedirectToPage(new { invoiceId = InvoiceId, clientId = ClientId });
            var account = await LoadFormAsync(connection, source, populateInput: false, ct);
            if (account is null || SelectedClient is null || !Ready) return Page();
            if (!ModelState.IsValid || !Input.Confirm || Input.Start < MinimumStart || Input.End < Input.Start
                || Input.AllowPartialPayments is not ("true" or "false"))
            {
                Error = "Revisa los campos, el calendario de fechas y la confirmación para programar el perfil mensual.";
                return Page();
            }

            var fiscal = ZohoBooksEstimates.RequireInvoiceFiscalProfile(account, SelectedClient);
            var usage = ZohoBooksEstimates.ResolveInvoiceCfdiUse(SelectedClient, Input.CfdiUse);
            if (!fiscal.ContactPeople.TryGetValue(Input.Recipient, out var recipientIds) || recipientIds.Count != 1)
                throw new InvalidOperationException("Selecciona un correo asociado a un único contacto de facturación en Zoho Books.");

            // A base invoice's catalog items are read again from Zoho on POST. The browser never assigns catalog IDs.
            foreach (var line in Input.Lines)
            {
                line.ItemId = source?.Lines.FirstOrDefault(x => x.Name == line.Name && x.SatProductCode == line.SatProductCode
                    && x.SatUnitCode == line.SatUnitCode && x.TaxId == line.TaxId)?.ItemId;
            }
            var lines = ZohoBooksEstimates.PrepareInvoiceLines(Input.Lines, Taxes);
            if (lines.Sum(x => x.quantity * x.rate) <= 0)
                throw new InvalidOperationException("El importe mensual de los conceptos debe ser mayor a cero.");
            var key = ZohoBooksEstimates.RecurrenceKey(account, InvoiceId, Input.Name);
            var operation = await db.ZohoRecurringInvoiceOperations.FindAsync([key], ct);
            if (operation is not null) return RedirectToPage(new { key });

            operation = new()
            {
                RequestKey = key, OrganizationId = connection.OrganizationId, DataCenter = connection.DataCenter,
                SourceInvoiceId = InvoiceId, ClientId = SelectedClient.Id, CustomerId = account.Customer.Id,
                ProfileName = Input.Name.Trim() + " · HNC-" + key[..12],
                CreatedAtUtc = DateTime.UtcNow, CreatedByUserId = User.FindFirstValue(ClaimTypes.NameIdentifier)
            };
            // The database claims the request before the external POST. An uncertain result keeps the claim for reconciliation.
            db.ZohoRecurringInvoiceOperations.Add(operation);
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException)
            {
                db.Entry(operation).State = EntityState.Detached;
                if (await db.ZohoRecurringInvoiceOperations.AnyAsync(x => x.RequestKey == key, ct))
                    return RedirectToPage(new { key });
                throw;
            }

            try
            {
                var profile = await zoho.CreateMonthlyProfileAsync(account, operation.ProfileName, key, usage, fiscal.TaxTreatment,
                    Input.AllowPartialPayments == "true", recipientIds[0], Input.Start, Input.End, Input.PaymentTerms, lines, ct);
                operation.RecurringInvoiceId = profile.Id;
            }
            catch (ZohoMutationException ex) when (!ex.MayHaveSucceeded)
            {
                db.ZohoRecurringInvoiceOperations.Remove(operation);
                await SaveOutcomeAsync();
                Error = ex.Message;
                return Page();
            }
            catch (ZohoMutationException) { return RedirectToPage(new { key }); }

            await SaveOutcomeAsync();
            return RedirectToPage(new { key });
        }
        catch (InvalidOperationException ex) { Error = ex.Message; }
        return Page();
    }

    private async Task LoadProfileAsync(ZohoRecurringInvoiceOperation operation, CancellationToken ct)
    {
        if (operation.RecurringInvoiceId is { } id)
        {
            Profile = await zoho.GetRecurringProfileAsync(id, operation.CustomerId, operation.OrganizationId, operation.DataCenter, ct);
            return;
        }
        Profile = await zoho.FindRecurringProfileAsync(operation.ProfileName, operation.CustomerId,
            operation.OrganizationId, operation.DataCenter, ct);
        if (Profile is null) return;
        operation.RecurringInvoiceId = Profile.Id;
        await SaveOutcomeAsync();
    }

    private async Task<ZohoCustomerAccount?> LoadFormAsync(ZohoBooksCredentials connection, ZohoRecurringSource? source,
        bool populateInput, CancellationToken ct)
    {
        if (source is not null)
        {
            SourceNumber = source.Number;
            if (CustomerId is not null && CustomerId != source.Account.Customer.Id)
                throw new InvalidOperationException("El cliente de Zoho no coincide con la factura base.");
            CustomerId = source.Account.Customer.Id;
            if (ClientId is null && source.Account.Rfc.Length > 0)
            {
                var candidates = await EligibleClients().Where(x => x.Rfc == source.Account.Rfc).Select(x => x.Id).Take(2).ToListAsync(ct);
                if (candidates.Count == 1) ClientId = candidates[0];
            }
        }

        RecentProfiles = await db.ZohoRecurringInvoiceOperations.AsNoTracking().Where(x => x.OrganizationId == connection.OrganizationId
            && x.DataCenter == connection.DataCenter && (ClientId == null || x.ClientId == ClientId))
            .OrderByDescending(x => x.CreatedAtUtc).Take(12).ToListAsync(ct);
        Clients = await EligibleClients().OrderBy(x => x.Name).ToListAsync(ct);
        if (ClientId is null) return null;
        SelectedClient = Clients.SingleOrDefault(x => x.Id == ClientId)
            ?? throw new InvalidOperationException("Selecciona un cliente activo de HN Control.");
        if (CustomerId is null)
        {
            var known = await db.Set<ZohoClientBinding>().AsNoTracking()
                .Where(x => x.ClientId == SelectedClient.Id && !x.IsProvisional && x.ContactId != null)
                .Select(x => new ZohoCustomerReference(x.OrganizationId, x.DataCenter, x.ContactId!)).ToListAsync(ct);
            known.AddRange(RecentProfiles.Select(x => new ZohoCustomerReference(x.OrganizationId, x.DataCenter, x.CustomerId)));
            CustomerMatches = await zoho.FindCustomersByRfcAsync(SelectedClient.Rfc, Search,
                SelectedClient.BillingEmail ?? SelectedClient.Email, SelectedClient.Name, known, ct);
            return null;
        }

        ZohoCustomerAccount account;
        if (source is not null)
        {
            account = source.Account;
            if (account.Connection.OrganizationId != connection.OrganizationId || account.Connection.DataCenter != connection.DataCenter
                || !account.IsActive || account.Rfc != ZohoBooksEstimates.RequireUniqueRfc(SelectedClient.Rfc))
                throw new InvalidOperationException("La cuenta activa y el RFC de la factura base deben coincidir con el cliente seleccionado.");
        }
        else
        {
            account = await zoho.GetVerifiedCustomerAsync(CustomerId, SelectedClient.Rfc, connection.OrganizationId, connection.DataCenter, ct);
        }
        Customer = account.Customer;
        var fiscal = ZohoBooksEstimates.RequireInvoiceFiscalProfile(account, SelectedClient);
        Recipients = fiscal.ContactPeople.Where(x => x.Value.Count == 1).Select(x => x.Key).Order().ToArray();
        if (Recipients.Count == 0)
            throw new InvalidOperationException("Completa el correo de facturación en la ficha del cliente y usa Sincronizar con Zoho para asociarlo al perfil mensual.");
        Taxes = await zoho.GetInvoiceTaxesAsync(connection, ct);
        if (populateInput)
        {
            var baseUsage = source?.CfdiUse is { } value && CfdiUses.ContainsKey(value) ? value :
                CfdiUses.FirstOrDefault(x => x.Value.ZohoKey == source?.CfdiUse).Key;
            Input = new()
            {
                OrganizationId = connection.OrganizationId, DataCenter = connection.DataCenter,
                Name = source is null ? "" : $"Mensual · {source.Number}",
                CfdiUse = baseUsage ?? SelectedClient.CfdiUseCodeDefault ?? "",
                PaymentTerms = source?.PaymentTerms ?? ClientBillingProfile.Read(SelectedClient).PaymentDays ?? 0,
                AllowPartialPayments = source?.PartialPayments?.ToString().ToLowerInvariant() ?? "",
                Start = new DateOnly(MinimumStart.Year, MinimumStart.Month, 1).AddMonths(MinimumStart.Day == 1 ? 0 : 1),
                Recipient = Recipients.FirstOrDefault(x => source?.Emails.Contains(x, StringComparer.OrdinalIgnoreCase) == true)
                    ?? Recipients.FirstOrDefault(x => x.Equals(SelectedClient.BillingEmail, StringComparison.OrdinalIgnoreCase))
                    ?? (Recipients.Count == 1 ? Recipients[0] : ""),
                Lines = source?.Lines.ToList() ?? [new()]
            };
        }
        Ready = true;
        return account;
    }

    private IQueryable<Client> EligibleClients() => db.Clients.AsNoTracking().Where(x => x.IsActive && !x.IsTemporaryLead);

    private async Task<bool> CanManageAsync() => AppRoles.IsGlobalAdmin(User)
        || (await actions.HasActionAsync(User, AppActions.BillingViewAll) && await actions.HasActionAsync(User, AppActions.BillingManage));

    private async Task SaveOutcomeAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await db.SaveChangesAsync(deadline.Token);
    }

    public static string StatusLabel(string status) => status switch
    {
        "active" => "Activo", "inactive" or "stopped" => "Detenido", "expired" => "Vencido", _ => "Sin estado informado"
    };

    public sealed class MonthlyInvoiceInput
    {
        [Required, StringLength(72)] public string Name { get; set; } = "";
        [Required, StringLength(32)] public string OrganizationId { get; set; } = "";
        [Required, StringLength(12)] public string DataCenter { get; set; } = "";
        [Required, EmailAddress, StringLength(254)] public string Recipient { get; set; } = "";
        [Required, StringLength(3)] public string CfdiUse { get; set; } = "";
        [Required, StringLength(5)] public string AllowPartialPayments { get; set; } = "";
        [Range(0, 365)] public int PaymentTerms { get; set; }
        public DateOnly Start { get; set; }
        public DateOnly? End { get; set; }
        public bool Confirm { get; set; }
        public List<ZohoInvoiceDraftLine> Lines { get; set; } = [new()];
    }
}
