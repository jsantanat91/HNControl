using System.Security.Claims;
using System.Security.Cryptography;
using HNControl.Web.Data;
using HNControl.Web.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace HNControl.Web.Services;

public sealed partial class SolutionProposalWorkflow(ApplicationDbContext db, ZohoBooksEstimates zoho,
    ZohoClientContactSync? clientSync = null)
{
    public static async Task<bool> CanViewAsync(ClaimsPrincipal user, IActionAccessService actions) =>
        AppRoles.IsGlobalAdmin(user) || (await actions.HasActionAsync(user, AppActions.SalesFeasibilityView)
            && (await actions.HasActionAsync(user, AppActions.ClientsEdit)
                || await actions.HasActionAsync(user, AppActions.SalesQuotesView)));

    public static async Task<bool> CanManageAsync(ClaimsPrincipal user, IActionAccessService actions) =>
        AppRoles.IsGlobalAdmin(user) || (await actions.HasActionAsync(user, AppActions.SalesFeasibilityView)
            && await actions.HasActionAsync(user, AppActions.ClientsEdit));

    public static bool CanStart(LevantamientoSurvey survey) => survey.DecidedAt.HasValue
        && LevantamientoSurveyService.IsViable(survey.Status)
        && survey.ServiceOrderId == null && survey.Client is { IsActive: true, IsTemporaryLead: false };

    public async Task<(Guid? Id, string? Error)> LinkAsync(Guid? clientId, Guid? surveyId, string estimateId,
        string? actor, CancellationToken ct)
    {
        estimateId = estimateId.Trim();
        if (estimateId.Length is < 1 or > 32 || !estimateId.All(char.IsAsciiDigit))
            return (null, "Introduce el ID numérico de la estimación en Zoho Books.");
        LevantamientoSurvey? survey = null;
        Client? client;
        if (surveyId is { } linkedSurveyId)
        {
            survey = await db.LevantamientoSurveys.Include(x => x.Client).FirstOrDefaultAsync(x => x.Id == linkedSurveyId, ct);
            if (survey == null || !CanStart(survey) || (clientId.HasValue && clientId != survey.ClientId))
                return (null, "Selecciona una factibilidad viable del mismo cliente, sin orden histórica.");
            client = survey.Client;
            if (await GetActiveForSurveyAsync(linkedSurveyId, ct) is { } activeId) return (activeId, null);
        }
        else
        {
            client = await db.Clients.AsNoTracking().SingleOrDefaultAsync(x => x.Id == clientId, ct);
        }
        if (client is not { IsActive: true, IsTemporaryLead: false })
            return (null, "Selecciona un cliente activo de HN Control.");

        var preliminary = CanUsePreliminaryRfc(client.Rfc);
        if (await GetExistingLinkAsync(estimateId, client.Id, surveyId, ct) is { } existing)
            return await VerifyExistingLinkAsync(existing, client, preliminary, ct);

        ZohoEstimateSnapshot snapshot;
        try
        {
            if (preliminary)
            {
                var binding = await GetBoundCustomerAsync(client.Id, ct);
                snapshot = await zoho.GetBoundEstimateAsync(estimateId, AccountReference(binding), ct);
            }
            else
            {
                ZohoBooksEstimates.RequireUniqueRfc(client.Rfc);
                snapshot = await zoho.GetAsync(estimateId, ct);
                await zoho.GetVerifiedCustomerAsync(snapshot.CustomerId, client.Rfc, snapshot.OrganizationId,
                    snapshot.DataCenter, ct);
            }
        }
        catch (InvalidOperationException ex) { return (null, ex.Message); }
        if (snapshot.ReferenceNumber.StartsWith("HN-", StringComparison.Ordinal)
            && Guid.TryParseExact(snapshot.ReferenceNumber.AsSpan(3), "N", out var reservationId))
        {
            var reservation = await db.SolutionProposals.AsNoTracking()
                .Where(p => p.Id == reservationId && p.VoidedAt == null && p.ZohoEstimateId == snapshot.ReferenceNumber
                    && p.ZohoOrganizationId == snapshot.OrganizationId && p.ZohoDataCenter == snapshot.DataCenter
                    && p.ZohoCustomerId == snapshot.CustomerId)
                .Select(p => new { p.ClientId, p.SurveyId }).SingleOrDefaultAsync(ct);
            if (reservation != null)
            {
                if (reservation.ClientId != client.Id || (surveyId.HasValue && surveyId != reservation.SurveyId))
                    return (null, "La estimación corresponde a otro expediente pendiente de sincronizar.");
                return (reservationId, await SyncAsync(reservationId, ct));
            }
        }
        var proposal = new SolutionProposal
        {
            SurveyId = surveyId,
            ClientId = client.Id,
            IsPreliminary = preliminary,
            ZohoEstimateId = estimateId,
            ZohoCustomerId = snapshot.CustomerId,
            ZohoOrganizationId = snapshot.OrganizationId,
            ZohoDataCenter = snapshot.DataCenter,
            CreatedByUserId = actor
        };
        ApplySnapshot(proposal, snapshot);
        // The survey concurrency check also serializes linking against a new feasibility decision/reopening.
        if (survey != null)
        {
            survey.UpdatedAt = DateTime.UtcNow;
            survey.UpdatedByUserId = actor;
        }
        db.SolutionProposals.Add(proposal);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return (null, "Cambió la factibilidad mientras se ligaba la propuesta. Actualiza y revisa su estado."); }
        catch (DbUpdateException ex)
        {
            if (await GetExistingLinkAsync(estimateId, client.Id, surveyId, ct) is { } concurrent)
                return await VerifyExistingLinkAsync(concurrent, client, preliminary, ct);
            if (ex.InnerException is not PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }) throw;
            return (null, "Ya existe una propuesta vigente. Actualiza la página.");
        }
        return (proposal.Id, null);
    }

    private async Task<(Guid? Id, string? Error)> VerifyExistingLinkAsync((Guid? Id, string? Error) result, Client client,
        bool preliminary, CancellationToken ct)
    {
        if (!result.Id.HasValue) return result;
        var stored = await db.SolutionProposals.AsNoTracking().Where(x => x.Id == result.Id && x.VoidedAt == null)
            .Select(x => new { x.IsPreliminary, x.ZohoCustomerId, x.ZohoOrganizationId, x.ZohoDataCenter })
            .SingleOrDefaultAsync(ct);
        if (stored == null) return (null, "La propuesta ya no está disponible.");
        if (!preliminary && !stored.IsPreliminary) return result;
        if (!ZohoBooksCredentials.IsNumericId(stored.ZohoCustomerId)
            || string.IsNullOrWhiteSpace(stored.ZohoOrganizationId) || string.IsNullOrWhiteSpace(stored.ZohoDataCenter))
            return (null, "No se pudo verificar la cuenta original de la estimación preliminar.");
        try
        {
            await VerifyEstimateCustomerAsync(client, stored.ZohoCustomerId!, stored.ZohoOrganizationId,
                stored.ZohoDataCenter, true, ct);
            return result;
        }
        catch (InvalidOperationException ex) { return (null, ex.Message); }
    }

    private async Task<(Guid? Id, string? Error)?> GetExistingLinkAsync(string estimateId, Guid clientId, Guid? surveyId,
        CancellationToken ct)
    {
        var existing = await db.SolutionProposals.AsNoTracking()
            .Where(x => x.ZohoEstimateId == estimateId && x.VoidedAt == null)
            .Select(x => new { x.Id, x.ClientId, x.SurveyId }).SingleOrDefaultAsync(ct);
        if (existing is null) return null;
        return existing.ClientId == clientId && (!surveyId.HasValue || existing.SurveyId == surveyId)
            ? (existing.Id, null) : (null, "La estimación ya está ligada a otra propuesta vigente.");
    }

    public async Task<string?> SyncAsync(Guid id, CancellationToken ct)
    {
        var proposal = await db.SolutionProposals.FindAsync([id], ct);
        if (proposal == null || proposal.VoidedAt.HasValue) return "La propuesta ya no está disponible para sincronizar.";
        try
        {
            ZohoCustomerReference? binding = null;
            if (proposal.IsPreliminary)
            {
                var client = await db.Clients.AsNoTracking().SingleOrDefaultAsync(x => x.Id == proposal.ClientId, ct);
                if (client is not { IsActive: true, IsTemporaryLead: false } || proposal.ZohoCustomerId is not { Length: > 0 } boundId)
                    return "La estimación preliminar requiere un cliente activo y su cuenta original de Zoho Books.";
                var verified = await VerifyEstimateCustomerAsync(client, boundId, proposal.ZohoOrganizationId,
                    proposal.ZohoDataCenter, true, ct);
                binding = AccountReference(verified);
            }
            if (!proposal.HasZohoEstimate)
            {
                if (proposal.ZohoCustomerId is not { } customerId) return "Falta el cliente Zoho de la solicitud.";
                var receipt = await zoho.FindDraftAsync(proposal.ZohoDraftReference, customerId, proposal.ZohoOrganizationId,
                    proposal.ZohoDataCenter, ct);
                if (receipt == null) return "Zoho todavía no confirmó esta referencia. Revisa la estimación en Zoho Books y vuelve a sincronizar.";
                ApplyReceipt(proposal, receipt);
                var syncError = await SaveAsync(ct);
                if (syncError != null) return syncError;
            }
            var snapshot = await zoho.GetBoundEstimateAsync(proposal.ZohoEstimateId, binding, ct);
            if (proposal.ZohoOrganizationId != snapshot.OrganizationId || proposal.ZohoDataCenter != snapshot.DataCenter)
                return "Conecta la organización original de Zoho Books para sincronizar esta propuesta.";
            if (proposal.ZohoCustomerId != null && proposal.ZohoCustomerId != snapshot.CustomerId)
                return "El cliente cambió en Zoho Books. Revisa el expediente antes de continuar.";
            ApplySnapshot(proposal, snapshot);
        }
        catch (InvalidOperationException ex) { return ex.Message; }
        return await SaveAsync(ct);
    }

    public async Task<string?> VoidAsync(Guid id, string? reason, string? actor, CancellationToken ct)
    {
        var cleanReason = (reason ?? "").Trim();
        if (cleanReason.Length is < 5 or > 600) return "Indica el motivo de la sustitución (entre 5 y 600 caracteres).";
        var proposal = await db.SolutionProposals.FindAsync([id], ct);
        if (proposal == null) return "No se encontró la propuesta.";
        if (proposal.VoidedAt.HasValue) return null;
        if (!proposal.HasZohoEstimate)
            return "La creación en Zoho Books está pendiente de confirmación. Sincroniza su referencia antes de archivar.";
        if (proposal.ZohoEmailAttemptedAt.HasValue && !proposal.ZohoEmailSentAt.HasValue &&
            proposal.ZohoStatus is "creating" or "draft")
            return "Hay un envío pendiente de confirmación en Zoho Books. Revisa y sincroniza la estimación.";
        if (proposal.ProviderSignedAt.HasValue || proposal.ClientServiceContractId.HasValue || proposal.ProjectId.HasValue)
            return "Una propuesta formalizada conserva sus firmas y su expediente.";
        proposal.VoidedAt = proposal.UpdatedAt = DateTime.UtcNow;
        proposal.VoidReason = cleanReason;
        proposal.VoidedByUserId = actor;
        return await SaveAsync(ct);
    }

    public static void ApplySnapshot(SolutionProposal proposal, ZohoEstimateSnapshot snapshot)
    {
        proposal.ZohoStatus = LevantamientoSurveyService.Clip(snapshot.Status, 40).ToLowerInvariant();
        if (!proposal.SigningIssuedAt.HasValue)
        {
            proposal.EstimateNumber = LevantamientoSurveyService.Clip(snapshot.Number, 120);
            proposal.ZohoCustomerName = LevantamientoSurveyService.Clip(snapshot.CustomerName, 200);
            proposal.PdfBytes = snapshot.PdfBytes;
            proposal.PdfSha256 = Convert.ToHexString(SHA256.HashData(snapshot.PdfBytes)).ToLowerInvariant();
        }
        proposal.SyncedAt = proposal.UpdatedAt = DateTime.UtcNow;
    }

    private async Task<string?> SaveAsync(CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); return null; }
        catch (DbUpdateConcurrencyException) { return "La propuesta cambió en otra sesión. Actualiza la página e inténtalo de nuevo."; }
    }
}
