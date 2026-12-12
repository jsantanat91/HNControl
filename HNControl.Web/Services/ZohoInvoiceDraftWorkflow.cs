using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using HNControl.Web.Data;
using HNControl.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Services;

public sealed class ZohoInvoiceDraftWorkflow(ApplicationDbContext db, ZohoBooksEstimates zoho)
{
    private DbSet<ZohoInvoiceDraftOperation> Operations => db.Set<ZohoInvoiceDraftOperation>();

    public static async Task<bool> CanManageAsync(ClaimsPrincipal user, IActionAccessService actions) =>
        AppRoles.IsGlobalAdmin(user) || (await actions.HasActionAsync(user, AppActions.BillingViewAll)
            && await actions.HasActionAsync(user, AppActions.BillingManage));

    internal async Task<IReadOnlyList<ZohoEstimateCustomer>> SearchCustomersAsync(Client client, string? search, CancellationToken ct)
    {
        List<ZohoCustomerReference> previous = [];
        if (string.IsNullOrWhiteSpace(search))
        {
            previous = await Operations.AsNoTracking().Where(x => x.ClientId == client.Id && x.Status == ZohoInvoiceDraftOperation.Confirmed)
                .OrderByDescending(x => x.CreatedAt).Take(10)
                .Select(x => new ZohoCustomerReference(x.OrganizationId, x.DataCenter, x.CustomerId)).ToListAsync(ct);
            previous.AddRange(await db.SolutionProposals.AsNoTracking()
                .Where(x => x.ClientId == client.Id && x.ZohoCustomerId != null && x.ZohoCustomerId != "")
                .OrderByDescending(x => x.CreatedAt).Take(10)
                .Select(x => new ZohoCustomerReference(x.ZohoOrganizationId, x.ZohoDataCenter, x.ZohoCustomerId!)).ToListAsync(ct));
            previous.InsertRange(0, await db.Set<ZohoClientBinding>().AsNoTracking()
                .Where(x => x.ClientId == client.Id && !x.IsProvisional && x.ContactId != null)
                .Select(x => new ZohoCustomerReference(x.OrganizationId, x.DataCenter, x.ContactId!)).ToListAsync(ct));
        }
        var email = string.IsNullOrWhiteSpace(client.BillingEmail) ? ClientCommunicationTemplates.Recipient(client) : client.BillingEmail;
        return await zoho.FindCustomersByRfcAsync(client.Rfc, search, email, client.Name, previous, ct);
    }

    internal async Task<ZohoInvoiceEstimateSource> ReadSourceAsync(Client client, SolutionProposal? proposal, string estimateId, CancellationToken ct)
    {
        if (proposal != null && (proposal.ClientId != client.Id || proposal.VoidedAt.HasValue || !proposal.HasZohoEstimate
            || proposal.ZohoEstimateId != estimateId || string.IsNullOrWhiteSpace(proposal.ZohoOrganizationId)
            || string.IsNullOrWhiteSpace(proposal.ZohoDataCenter)))
            throw new InvalidOperationException("La estimación no está vinculada a un expediente vigente de este cliente.");
        const string preliminaryMessage = "La estimación es provisional. Genera una nueva estimación con los datos fiscales verificados para convertirla a factura.";
        if (proposal?.IsPreliminary == true)
            throw new InvalidOperationException(preliminaryMessage);

        var connection = await zoho.GetInvoiceConnectionAsync(ct);
        if (await db.SolutionProposals.AsNoTracking().AnyAsync(x => x.IsPreliminary
            && x.ZohoEstimateId == estimateId && x.ZohoOrganizationId == connection.OrganizationId
            && x.ZohoDataCenter == connection.DataCenter, ct))
            throw new InvalidOperationException(preliminaryMessage);

        var source = await zoho.ReadAcceptedEstimateForInvoiceAsync(estimateId, client,
            proposal?.ZohoOrganizationId ?? connection.OrganizationId, proposal?.ZohoDataCenter ?? connection.DataCenter, ct);
        if (source.Reference.StartsWith("HN-", StringComparison.Ordinal)
            && await db.SolutionProposals.AsNoTracking().AnyAsync(x => x.IsPreliminary
                && x.ZohoEstimateId == source.Reference && x.ZohoOrganizationId == connection.OrganizationId
                && x.ZohoDataCenter == connection.DataCenter && x.ZohoCustomerId == source.Account.Customer.Id, ct))
            throw new InvalidOperationException(preliminaryMessage);
        if (proposal != null && source.Account.Customer.Id != proposal.ZohoCustomerId)
            throw new InvalidOperationException("La cuenta de la estimación no coincide con la registrada en la propuesta.");
        return source;
    }

    internal Task<ZohoInvoiceDraftOperation?> GetOperationAsync(Guid id, CancellationToken ct) =>
        Operations.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);

    internal Task<ZohoInvoiceDraftOperation?> FindEstimateOperationAsync(string estimateId, ZohoBooksCredentials connection, CancellationToken ct) =>
        Operations.AsNoTracking().Where(x => x.EstimateId == estimateId && x.Status != ZohoInvoiceDraftOperation.Rejected
            && x.OrganizationId == connection.OrganizationId && x.DataCenter == connection.DataCenter).SingleOrDefaultAsync(ct);

    internal Task<List<ZohoInvoiceDraftOperation>> GetHistoryAsync(Guid clientId, CancellationToken ct) =>
        Operations.AsNoTracking().Where(x => x.ClientId == clientId)
            .OrderByDescending(x => x.Status == ZohoInvoiceDraftOperation.Submitted).ThenByDescending(x => x.CreatedAt).Take(8).ToListAsync(ct);

    internal async Task<IReadOnlyList<ZohoInvoiceTax>> GetTaxesAsync(CancellationToken ct)
    {
        var connection = await zoho.GetInvoiceConnectionAsync(ct);
        return await zoho.GetInvoiceTaxesAsync(connection, ct);
    }

    internal async Task<ZohoInvoiceDraftOperation> CreateAsync(Guid operationId, Client client, SolutionProposal? proposal,
        string? estimateId, InvoiceCreationRequest draft, string? actor, CancellationToken ct)
    {
        if (operationId == Guid.Empty) throw new InvalidOperationException("Actualiza la página para iniciar una solicitud de factura.");
        if (await GetOperationAsync(operationId, ct) is { } previous) return previous;
        if (draft.IssueDate == default || draft.DueDate < draft.IssueDate)
            throw new InvalidOperationException("Revisa la fecha de emisión y el vencimiento de la factura.");
        if (draft.Lines.Count is < 1 or > 25) throw new InvalidOperationException("Captura entre 1 y 25 conceptos.");

        var source = estimateId != null ? await ReadSourceAsync(client, proposal, estimateId, ct) : null;
        var account = source?.Account ?? await zoho.GetVerifiedCustomerAsync(draft.CustomerId, client.Rfc, null, null, ct);
        if (source != null)
        {
            if (await FindEstimateOperationAsync(source.Id, account.Connection, ct) is { } previousEstimate) return previousEstimate;
            ApplySource(draft, source);
        }
        else
        {
            var itemIds = draft.Lines.Select(line => line.ItemId).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToArray();
            foreach (var id in itemIds)
            {
                var item = await zoho.GetInvoiceCatalogItemAsync(account.Connection, id!, ct);
                if (item.TaxId.Length > 0 && draft.Lines.Any(line => line.ItemId == id && line.TaxId == "none"))
                    throw new InvalidOperationException("Para un concepto del catálogo con impuesto configurado, selecciona el impuesto correspondiente en Zoho Books.");
            }
        }
        var fiscal = ZohoBooksEstimates.RequireInvoiceFiscalProfile(account, client);
        var recipientId = ZohoBooksEstimates.InvoiceRecipientId(account, client);
        var paymentDays = draft.DueDate == null ? ClientBillingProfile.Read(client).PaymentDays : null;
        var usage = ZohoBooksEstimates.ResolveInvoiceCfdiUse(client, draft.CfdiUseCode);
        var taxes = await zoho.GetInvoiceTaxesAsync(account.Connection, ct);
        var lines = ZohoBooksEstimates.PrepareInvoiceLines(draft.Lines, taxes);
        var draftKey = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            account.Customer.Id, EstimateId = source?.Id, draft.IssueDate, draft.DueDate,
            draft.IncludesTax, Notes = draft.Notes?.Trim(), Usage = usage, Lines = lines, Charges = source?.Charges
        })));
        var operation = new ZohoInvoiceDraftOperation
        {
            Id = operationId, ClientId = client.Id, ProposalId = proposal?.Id, CreatedByUserId = actor,
            OrganizationId = account.Connection.OrganizationId, DataCenter = account.Connection.DataCenter,
            CustomerId = account.Customer.Id, EstimateId = source?.Id, DraftKey = draftKey,
            EstimateTotal = source?.Total, EstimateCurrency = source?.Currency
        };
        Operations.Add(operation);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            db.Entry(operation).State = EntityState.Detached;
            var existing = await GetOperationAsync(operation.Id, ct);
            if (existing != null) return existing;
            if (source != null && await FindEstimateOperationAsync(source.Id, account.Connection, ct) is { } sameEstimate)
                return sameEstimate;
            existing = await Operations.AsNoTracking().SingleOrDefaultAsync(x => x.OrganizationId == operation.OrganizationId
                && x.DataCenter == operation.DataCenter && x.DraftKey == draftKey && x.Status == ZohoInvoiceDraftOperation.Submitted, ct);
            if (existing != null) return existing;
            throw;
        }

        try
        {
            var invoice = await zoho.CreateInvoiceDraftAsync(account, fiscal, draft, lines, usage, operation, source?.Charges,
                recipientId, paymentDays, ct);
            ApplyInvoice(operation, invoice);
        }
        catch (ZohoMutationException ex)
        {
            operation.Error = LevantamientoSurveyService.Clip(ex.Message, 600);
            if (!ex.MayHaveSucceeded) operation.Status = ZohoInvoiceDraftOperation.Rejected;
        }
        return await PersistResultAsync(operation);
    }

    internal async Task<ZohoInvoiceDraftOperation?> ReconcileAsync(Guid id, CancellationToken ct)
    {
        var operation = await Operations.SingleOrDefaultAsync(x => x.Id == id, ct);
        if (operation == null || operation.Status != ZohoInvoiceDraftOperation.Submitted) return operation;
        var invoice = await zoho.ReconcileInvoiceDraftAsync(operation, ct);
        if (invoice == null) return operation;
        ApplyInvoice(operation, invoice);
        return await PersistResultAsync(operation);
    }

    private static void ApplyInvoice(ZohoInvoiceDraftOperation operation, ZohoBooksEstimates.InvoiceSummary invoice)
    {
        operation.InvoiceId = invoice.Id;
        operation.InvoiceNumber = invoice.Number;
        operation.Status = ZohoInvoiceDraftOperation.Confirmed;
        operation.Error = EstimateTotalMismatch(operation, invoice)
            ? "El borrador quedó guardado. Revisa el total y la moneda contra la estimación antes de emitirlo."
            : null;
    }

    public static bool EstimateTotalMismatch(ZohoInvoiceDraftOperation operation, ZohoBooksEstimates.InvoiceSummary invoice) =>
        operation.EstimateTotal.HasValue && (operation.EstimateTotal != invoice.Total
            || !string.Equals(operation.EstimateCurrency, invoice.Currency, StringComparison.OrdinalIgnoreCase));

    private async Task<ZohoInvoiceDraftOperation> PersistResultAsync(ZohoInvoiceDraftOperation operation)
    {
        operation.UpdatedAt = DateTime.UtcNow;
        // The external write may already exist even if the browser disconnects.
        try { await db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateException)
        {
            db.Entry(operation).State = EntityState.Detached;
            return await GetOperationAsync(operation.Id, CancellationToken.None) ?? operation;
        }
        return operation;
    }

    private static void ApplySource(InvoiceCreationRequest draft, ZohoInvoiceEstimateSource source)
    {
        if (draft.CustomerId != source.Account.Customer.Id || draft.Lines.Count != source.Lines.Count || draft.IncludesTax != source.IncludesTax)
            throw new InvalidOperationException("La estimación cambió en Zoho Books. Recarga la factura para recuperar los datos vigentes.");
        for (var i = 0; i < draft.Lines.Count; i++)
        {
            var posted = draft.Lines[i];
            var current = source.Lines[i];
            if (posted.Name != current.Name || posted.Quantity != current.Quantity || posted.Rate != current.Rate)
                throw new InvalidOperationException("Los conceptos de la estimación cambiaron. Recarga la factura para usar los importes vigentes.");
            if (current.TaxId != null && posted.TaxId != current.TaxId)
                throw new InvalidOperationException("Conserva el impuesto de la estimación para facturar con el importe aprobado.");
            posted.Description = current.Description;
            posted.ItemId = current.ItemId;
            posted.SourceDiscountAmount = current.SourceDiscountAmount;
        }
    }
}
