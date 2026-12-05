using HNControl.Web.Data;
using HNControl.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Services;

public sealed class ZohoInvoiceDispatch(ApplicationDbContext db, ZohoBooksEstimates zoho)
{
    public const string Stamp = "stamp";
    public const string Email = "email";

    public async Task<List<ZohoInvoiceAction>> ReadActionsAsync(ZohoBooksEstimates.InvoiceDetail detail, CancellationToken ct) =>
        await ActionsFor(detail).AsNoTracking().ToListAsync(ct);

    public async Task<bool> EstimateTotalMismatchAsync(ZohoBooksEstimates.InvoiceDetail detail, CancellationToken ct)
    {
        var conversions = await db.ZohoInvoiceDraftOperations.AsNoTracking()
            .Where(x => x.OrganizationId == detail.Organization && x.DataCenter == detail.DataCenter
                && x.InvoiceId == detail.Invoice.Id && x.EstimateTotal.HasValue).ToListAsync(ct);
        return conversions.Any(x => ZohoInvoiceDraftWorkflow.EstimateTotalMismatch(x, detail.Invoice));
    }

    public static bool CanStamp(ZohoBooksEstimates.InvoiceDetail detail) =>
        detail.Invoice.Status is "draft" or "approved" or "sent" or "viewed" or "unpaid" or "overdue" or "paid" or "partially_paid"
        && detail.FiscalUuid is null && !detail.FiscalUuidPresent
        && detail.FiscalStatus is "" or "not_pushed" or "yet_to_be_pushed" or "ready_to_push"
        && ZohoBooksCredentials.IsNumericId(detail.Invoice.CustomerId);

    public static bool CanEmail(ZohoBooksEstimates.InvoiceDetail detail) => detail.FiscalUuid.HasValue
        && !detail.WasEmailed && detail.CanBeEmailed && ZohoBooksCredentials.IsNumericId(detail.Invoice.CustomerId);

    public async Task RequestAsync(string invoiceId, string action, string confirmation, string actor, CancellationToken ct)
    {
        var detail = await zoho.GetInvoiceAsync(invoiceId, ct);
        if (await EstimateTotalMismatchAsync(detail, ct))
            throw new InvalidOperationException("El total o la moneda difiere de la estimación de origen. Revisa el borrador en Zoho antes de continuar.");
        ZohoBooksEstimates.InvoiceEmailPreview? email = null;
        if (action == Stamp)
        {
            if (!CanStamp(detail)) throw new InvalidOperationException("El estado de Zoho no permite solicitar el timbrado de esta factura.");
            if (string.IsNullOrWhiteSpace(detail.CfdiUse) || string.IsNullOrWhiteSpace(detail.PaymentForm))
                throw new InvalidOperationException("Completa en Zoho el uso del CFDI y la forma de pago antes de timbrar.");
            if (!string.Equals(detail.ActionToken, confirmation, StringComparison.Ordinal))
                throw new InvalidOperationException("La factura cambió. Revisa el folio y su importe antes de confirmar el timbrado.");
        }
        else if (action == Email)
        {
            if (!CanEmail(detail)) throw new InvalidOperationException("Zoho ya registra el envío o la factura no está lista para enviarse.");
            email = await zoho.GetInvoiceEmailPreviewAsync(detail, ct);
            if (!string.Equals(email.Confirmation, confirmation, StringComparison.Ordinal))
                throw new InvalidOperationException("Cambió la factura o sus destinatarios en Zoho. Revisa el envío antes de confirmar.");
        }
        else throw new ArgumentOutOfRangeException(nameof(action));

        var reserved = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ZohoInvoiceActions" ("Organization", "DataCenter", "InvoiceId", "Action", "RequestedBy", "RequestedAt")
            VALUES ({detail.Organization}, {detail.DataCenter}, {invoiceId}, {action}, {actor}, {DateTimeOffset.UtcNow})
            ON CONFLICT ("Organization", "DataCenter", "InvoiceId", "Action") DO NOTHING
            """, ct);
        if (reserved == 0)
            throw new InvalidOperationException("La solicitud ya quedó registrada. Actualiza el estado de la factura en Zoho antes de continuar.");

        var entry = ActionsFor(detail).Where(x => x.Action == action);
        try
        {
            if (email is null) await zoho.RequestInvoiceStampAsync(detail, ct);
            else await zoho.RequestInvoiceEmailAsync(detail, email, ct);
            var accepted = DateTimeOffset.UtcNow;
            await entry.ExecuteUpdateAsync(e => e.SetProperty(x => x.AcceptedAt, accepted), CancellationToken.None);
        }
        catch (ZohoMutationException ex) when (!ex.MayHaveSucceeded)
        {
            await entry.ExecuteDeleteAsync(CancellationToken.None);
            throw;
        }
    }

    private IQueryable<ZohoInvoiceAction> ActionsFor(ZohoBooksEstimates.InvoiceDetail detail) => db.ZohoInvoiceActions
        .Where(x => x.Organization == detail.Organization && x.DataCenter == detail.DataCenter && x.InvoiceId == detail.Invoice.Id);
}
