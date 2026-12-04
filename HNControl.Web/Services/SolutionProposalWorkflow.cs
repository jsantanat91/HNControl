using System.Security.Claims;
using System.Security.Cryptography;
using HNControl.Web.Data;
using HNControl.Web.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace HNControl.Web.Services;

public sealed class SolutionProposalWorkflow(ApplicationDbContext db, ZohoBooksEstimates zoho)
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

    public async Task<(Guid? Id, string? Error)> LinkAsync(Guid surveyId, string estimateId, string? actor, CancellationToken ct)
    {
        estimateId = estimateId.Trim();
        if (estimateId.Length is < 1 or > 32 || !estimateId.All(char.IsAsciiDigit))
            return (null, "Introduce el ID numérico de la estimación en Zoho Books.");
        var survey = await db.LevantamientoSurveys.Include(x => x.Client).FirstOrDefaultAsync(x => x.Id == surveyId, ct);
        if (survey == null || !CanStart(survey))
            return (null, "Se necesita una factibilidad viable con cliente activo y sin orden histórica.");
        var existing = await db.SolutionProposals.Where(x => x.SurveyId == surveyId && x.VoidedAt == null)
            .Select(x => (Guid?)x.Id).SingleOrDefaultAsync(ct);
        if (existing.HasValue) return (existing, null);
        if (await db.SolutionProposals.AnyAsync(x => x.ZohoEstimateId == estimateId && x.VoidedAt == null, ct))
            return (null, "La estimación ya está ligada a otra propuesta vigente.");

        ZohoEstimateSnapshot snapshot;
        try { snapshot = await zoho.GetAsync(estimateId, ct); }
        catch (InvalidOperationException ex) { return (null, ex.Message); }
        var proposal = new SolutionProposal
        {
            SurveyId = surveyId,
            ClientId = survey.ClientId!.Value,
            ZohoEstimateId = estimateId,
            ZohoOrganizationId = snapshot.OrganizationId,
            ZohoDataCenter = snapshot.DataCenter,
            CreatedByUserId = actor
        };
        ApplySnapshot(proposal, snapshot);
        // The survey concurrency check also serializes linking against a new feasibility decision/reopening.
        survey.UpdatedAt = DateTime.UtcNow;
        survey.UpdatedByUserId = actor;
        db.SolutionProposals.Add(proposal);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return (null, "Cambió la factibilidad mientras se ligaba la propuesta. Actualiza y revisa su estado."); }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        { return (null, "Ya existe una propuesta vigente o esa estimación acaba de ligarse. Actualiza la página."); }
        return (proposal.Id, null);
    }

    public async Task<string?> SyncAsync(Guid id, CancellationToken ct)
    {
        var proposal = await db.SolutionProposals.FindAsync([id], ct);
        if (proposal == null || proposal.VoidedAt.HasValue) return "La propuesta ya no está disponible para sincronizar.";
        try
        {
            var snapshot = await zoho.GetAsync(proposal.ZohoEstimateId, ct);
            if (proposal.ZohoOrganizationId != snapshot.OrganizationId || proposal.ZohoDataCenter != snapshot.DataCenter)
                return "Conecta la organización original de Zoho Books para sincronizar esta propuesta.";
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
