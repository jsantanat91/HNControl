using HNControl.Web.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace HNControl.Web.Services;

public sealed partial class SolutionProposalWorkflow
{
    public static bool CanUsePreliminaryRfc(string? rfc) => string.IsNullOrWhiteSpace(rfc)
        || LevantamientoSurveyService.NormalizeId(rfc) is "XAXX010101000" or "XEXX010101000";

    public async Task<IReadOnlyList<ZohoEstimateCustomer>> ListZohoCustomersAsync(Guid clientId, string? search,
        CancellationToken ct)
    {
        var client = await db.Clients.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == clientId && x.IsActive && !x.IsTemporaryLead, ct)
            ?? throw new InvalidOperationException("Selecciona un cliente activo de HN Control.");
        if (CanUsePreliminaryRfc(client.Rfc)) return [(await GetBoundCustomerAsync(client.Id, ct)).Customer];
        var previous = new List<ZohoCustomerReference>();
        if (string.IsNullOrWhiteSpace(search))
        {
            previous = await db.Set<ZohoClientBinding>().AsNoTracking()
                .Where(x => x.ClientId == client.Id && x.ContactId != null && !x.IsProvisional)
                .Select(x => new ZohoCustomerReference(x.OrganizationId, x.DataCenter, x.ContactId!)).ToListAsync(ct);
            var historical = await db.SolutionProposals.AsNoTracking()
                .Where(x => x.ClientId == client.Id && x.ZohoCustomerId != null && x.ZohoCustomerId != "")
                .OrderByDescending(x => x.CreatedAt).Take(10)
                .Select(x => new ZohoCustomerReference(x.ZohoOrganizationId, x.ZohoDataCenter, x.ZohoCustomerId!))
                .ToListAsync(ct);
            previous.AddRange(historical);
        }
        return await zoho.FindCustomersByRfcAsync(client.Rfc, search, ClientCommunicationTemplates.Recipient(client),
            client.Name, previous, ct);
    }

    public async Task<ClientContactRoute?> GetZohoRecipientsAsync(Guid id, CancellationToken ct)
    {
        var stored = await db.SolutionProposals.AsNoTracking().Where(p => p.Id == id && p.VoidedAt == null)
            .Select(p => p.ZohoRecipientsJson).SingleOrDefaultAsync(ct);
        return ClientContactRouting.Read(stored);
    }

    public async Task<(Guid? Id, string? Error)> CreateAsync(Guid? clientId, Guid? surveyId, Guid requestId,
        ZohoEstimateDraft draft, string? actor, CancellationToken ct)
    {
        if (requestId == Guid.Empty || string.IsNullOrWhiteSpace(actor))
            return (null, "Recarga el formulario antes de crear la estimación.");

        LevantamientoSurvey? survey = null;
        Client? client;
        if (surveyId is { } linkedSurveyId)
        {
            survey = await db.LevantamientoSurveys.Include(x => x.Client)
                .SingleOrDefaultAsync(x => x.Id == linkedSurveyId, ct);
            if (survey == null || !CanStart(survey) || (clientId.HasValue && clientId != survey.ClientId))
                return (null, "Selecciona una factibilidad viable del mismo cliente, sin orden histórica.");
            client = survey.Client;
        }
        else
        {
            client = await db.Clients.AsNoTracking().SingleOrDefaultAsync(x => x.Id == clientId, ct);
        }
        if (client is not { IsActive: true, IsTemporaryLead: false })
            return (null, "Selecciona un cliente activo de HN Control.");

        if (await ReadCreateReservationAsync(requestId, client.Id, surveyId, actor, ct) is { } reserved)
            return reserved;
        if (surveyId.HasValue)
        {
            var activeId = await GetActiveForSurveyAsync(surveyId.Value, ct);
            if (activeId.HasValue) return (activeId, null);
        }
        if (ValidateDraft(draft) is { } invalid) return (null, invalid);

        var preliminary = CanUsePreliminaryRfc(client.Rfc);
        ZohoCustomerAccount customer;
        string? recipients;
        try
        {
            customer = await VerifyEstimateCustomerAsync(client, draft.CustomerId.Trim(), null, null, preliminary, ct);
            draft.Contacts.Configured = true;
            recipients = await ClientContactRouting.CaptureAsync(db, client.Id, draft.Contacts);
            RequireMatchingRecipients(customer, ClientContactRouting.Resolve(recipients, client));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return (null, ex.Message); }

        var proposal = new SolutionProposal
        {
            Id = requestId,
            SurveyId = surveyId,
            ClientId = client.Id,
            IsPreliminary = preliminary,
            CreatedByUserId = actor,
            ZohoOrganizationId = customer.Connection.OrganizationId,
            ZohoDataCenter = customer.Connection.DataCenter,
            ZohoCustomerId = customer.Customer.Id,
            ZohoCustomerName = LevantamientoSurveyService.Clip(customer.Customer.Name, 200),
            ZohoRecipientsJson = recipients,
            NotificationContactsJson = recipients,
            ZohoStatus = "creating"
        };
        // Persist the reservation before the external request. Only this request can dispatch the POST.
        proposal.ZohoEstimateId = proposal.ZohoDraftReference;
        proposal.EstimateNumber = proposal.ZohoDraftReference;
        if (survey != null)
        {
            survey.UpdatedAt = DateTime.UtcNow;
            survey.UpdatedByUserId = actor;
        }
        db.SolutionProposals.Add(proposal);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException)
        {
            if (await ReadCreateReservationAsync(requestId, client.Id, surveyId, actor, ct) is { } concurrent)
                return concurrent;
            return (null, "La factibilidad cambió mientras se preparaba la propuesta. Recarga la página.");
        }
        catch (DbUpdateException ex)
        {
            if (await ReadCreateReservationAsync(requestId, client.Id, surveyId, actor, ct) is { } concurrent)
                return concurrent;
            if (surveyId.HasValue && await GetActiveForSurveyAsync(surveyId.Value, ct) is { } activeId)
                return (activeId, null);
            if (ex.InnerException is not PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }) throw;
            return (null, "Otra solicitud ya reservó esta estimación. Recarga la página.");
        }

        ZohoEstimateReceipt receipt;
        try { receipt = await zoho.CreateDraftAsync(customer, draft, proposal.ZohoDraftReference, ct); }
        catch (ZohoMutationException ex)
        {
            if (ex.MayHaveSucceeded) return (proposal.Id, ex.Message);
            proposal.VoidedAt = proposal.UpdatedAt = DateTime.UtcNow;
            proposal.VoidedByUserId = actor;
            proposal.ZohoStatus = "rejected";
            proposal.VoidReason = LevantamientoSurveyService.Clip(ex.Message, 600);
            var storeError = await SaveAsync(CancellationToken.None);
            return storeError is null ? (null, ex.Message) : (proposal.Id, storeError);
        }

        ApplyReceipt(proposal, receipt);
        var saveError = await SaveAsync(CancellationToken.None);
        if (saveError != null) return (proposal.Id, saveError);
        var pdfError = await SyncAsync(proposal.Id, ct);
        return (proposal.Id, pdfError);
    }

    private async Task<(Guid? Id, string? Error)?> ReadCreateReservationAsync(Guid requestId, Guid clientId,
        Guid? surveyId, string actor, CancellationToken ct)
    {
        var reservation = await db.SolutionProposals.AsNoTracking().Where(p => p.Id == requestId)
            .Select(p => new { p.Id, p.ClientId, p.SurveyId, p.CreatedByUserId, p.ZohoStatus, p.VoidReason })
            .SingleOrDefaultAsync(ct);
        if (reservation == null) return null;
        if (reservation.ClientId != clientId || reservation.SurveyId != surveyId || reservation.CreatedByUserId != actor)
            return (null, "Recarga el formulario para generar una nueva referencia.");
        if (reservation.ZohoStatus == "rejected")
            return (null, reservation.VoidReason ?? "Zoho Books rechazó la creación.");
        return (reservation.Id, reservation.ZohoStatus == "creating"
            ? "La creación sigue pendiente de confirmación. Sincroniza la estimación si aún no aparece el folio." : null);
    }

    private Task<Guid?> GetActiveForSurveyAsync(Guid surveyId, CancellationToken ct) =>
        db.SolutionProposals.AsNoTracking().Where(p => p.SurveyId == surveyId && p.VoidedAt == null)
            .Select(p => (Guid?)p.Id).SingleOrDefaultAsync(ct);

    public async Task<string?> SendAsync(Guid id, string? actor, CancellationToken ct)
    {
        var proposal = await db.SolutionProposals.Include(p => p.Client).SingleOrDefaultAsync(p => p.Id == id, ct);
        if (proposal == null || proposal.VoidedAt.HasValue || proposal.Client is not { IsActive: true, IsTemporaryLead: false } client)
            return "La propuesta ya no está disponible para enviar.";
        if (proposal.ZohoEmailSentAt.HasValue) return "Zoho Books ya confirmó el envío de esta estimación.";
        if (proposal.ZohoEmailAttemptedAt.HasValue)
            return "Ya hay un intento de envío registrado. Verifica el estado en Zoho Books y sincroniza la propuesta.";
        if (!proposal.HasZohoEstimate || proposal.ZohoStatus != "draft" || proposal.SigningIssuedAt.HasValue
            || string.IsNullOrWhiteSpace(proposal.ZohoCustomerId) || string.IsNullOrWhiteSpace(proposal.ZohoRecipientsJson)
            || proposal.PdfBytes is not { Length: > 0 })
            return "Para enviar se necesita un borrador creado en Control, su PDF y los destinatarios confirmados.";

        ZohoCustomerAccount customer;
        ClientContactRoute route;
        try
        {
            customer = await VerifyEstimateCustomerAsync(client, proposal.ZohoCustomerId, proposal.ZohoOrganizationId,
                proposal.ZohoDataCenter, proposal.IsPreliminary, ct);
            route = ClientContactRouting.Resolve(proposal.ZohoRecipientsJson, client);
            var selection = ClientContactRouting.Selection(proposal.ZohoRecipientsJson);
            var latest = ClientContactRouting.Resolve(await ClientContactRouting.CaptureAsync(db, client.Id, selection), client);
            if (!string.Equals(route.Primary.Email, latest.Primary.Email, StringComparison.OrdinalIgnoreCase)
                || !route.Copies.Select(x => x.Email).ToHashSet(StringComparer.OrdinalIgnoreCase)
                    .SetEquals(latest.Copies.Select(x => x.Email)))
                return "Los datos de los destinatarios cambiaron en HN Control. Revisa la propuesta antes de enviarla.";
            RequireMatchingRecipients(customer, route);
            var current = await zoho.GetReceiptAsync(customer.Connection, proposal.ZohoEstimateId, ct);
            if (current.CustomerId != customer.Customer.Id)
                return "El cliente de la estimación cambió en Zoho Books. Revisa el cliente y sus contactos.";
            if (current.Status != "draft")
                return "La estimación ya cambió de estado en Zoho Books. Sincronízala antes de continuar.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return ex.Message; }

        // Do not repeat the email if Zoho accepted it but its response was lost. Another writer cannot reserve this attempt.
        proposal.ZohoEmailAttemptedAt = proposal.UpdatedAt = DateTime.UtcNow;
        var saveError = await SaveAsync(ct);
        if (saveError != null) return saveError;
        try
        {
            await zoho.SendEstimateAsync(customer.Connection, proposal.ZohoEstimateId, route, ct);
        }
        catch (ZohoMutationException ex)
        {
            if (ex.MayHaveSucceeded) return ex.Message;
            proposal.ZohoEmailAttemptedAt = null;
            proposal.UpdatedAt = DateTime.UtcNow;
            return await SaveAsync(CancellationToken.None) ?? ex.Message;
        }

        proposal.ZohoEmailSentAt = proposal.UpdatedAt = DateTime.UtcNow;
        proposal.ZohoEmailSentByUserId = actor;
        proposal.ZohoStatus = "sent";
        return await SaveAsync(CancellationToken.None);
    }

    private static string? ValidateDraft(ZohoEstimateDraft draft)
    {
        if (!ZohoBooksCredentials.IsNumericId(draft.CustomerId?.Trim()))
            return "Selecciona el cliente de Zoho Books para esta estimación.";
        if (draft.Lines is not { Count: > 0 and <= 30 })
            return "Captura entre 1 y 30 conceptos.";
        if (draft.ExpiryDate is { } expiry && expiry < DateOnly.FromDateTime(DateTime.Today))
            return "La vigencia debe ser de hoy en adelante.";
        if (draft.Notes?.Trim().Length > 4000 || draft.Terms?.Trim().Length > 4000)
            return "Las notas y condiciones admiten hasta 4000 caracteres cada una.";
        foreach (var line in draft.Lines)
        {
            var item = line?.ItemId?.Trim();
            var tax = line?.TaxId?.Trim();
            if (line == null || (!string.IsNullOrEmpty(item) && !ZohoBooksCredentials.IsNumericId(item))
                || (!string.IsNullOrEmpty(tax) && !ZohoBooksCredentials.IsNumericId(tax)))
                return "El ID de artículo y el de impuesto deben ser numéricos cuando se capturan.";
            if ((string.IsNullOrEmpty(item) && string.IsNullOrWhiteSpace(line.Name)) || line.Name?.Trim().Length > 160
                || line.Description?.Trim().Length > 2000)
                return "Agrega un nombre válido para cada concepto y revisa la longitud de sus descripciones.";
            if (line.Quantity <= 0 || line.Quantity > 1000000m || line.Rate is < 0 or > 100000000m
                || decimal.Round(line.Quantity, 4) != line.Quantity || decimal.Round(line.Rate, 4) != line.Rate)
                return "Revisa cantidades y precios. Se admiten hasta cuatro decimales.";
        }
        return draft.Lines.Any(x => x.Rate > 0) ? null : "Captura el precio de al menos un concepto.";
    }

    private static void RequireMatchingRecipients(ZohoCustomerAccount customer, ClientContactRoute route)
    {
        if (!customer.Emails.Contains(route.Primary.Email) || route.Copies.Any(c => !customer.Emails.Contains(c.Email)))
            throw new InvalidOperationException("El contacto principal y las copias deben estar registrados en el cliente seleccionado de Zoho Books.");
    }

    private Task<ZohoCustomerAccount> GetBoundCustomerAsync(Guid clientId, CancellationToken ct) => clientSync is null
        ? throw new InvalidOperationException("Sincroniza la cuenta individual del cliente en Zoho Books para continuar.")
        : clientSync.GetVerifiedBoundCustomerAsync(clientId, ct);

    private static ZohoCustomerReference AccountReference(ZohoCustomerAccount customer) =>
        new(customer.Connection.OrganizationId, customer.Connection.DataCenter, customer.Customer.Id);

    private async Task<ZohoCustomerAccount> VerifyEstimateCustomerAsync(Client client, string customerId,
        string? organizationId, string? dataCenter, bool preliminary, CancellationToken ct)
    {
        if (!preliminary) return await zoho.GetVerifiedCustomerAsync(customerId, client.Rfc, organizationId, dataCenter, ct);
        if (!CanUsePreliminaryRfc(client.Rfc) && ZohoBooksEstimates.ValidOwnRfc(client.Rfc).Length == 0)
            throw new InvalidOperationException("Corrige el RFC inválido de la ficha del cliente para continuar.");
        var account = await GetBoundCustomerAsync(client.Id, ct);
        if (account.Customer.Id != customerId || (organizationId != null
            && (account.Connection.OrganizationId != organizationId || account.Connection.DataCenter != dataCenter)))
            throw new InvalidOperationException("La estimación preliminar debe usar la cuenta individual de Zoho vinculada a este cliente.");
        return account;
    }

    private static void ApplyReceipt(SolutionProposal proposal, ZohoEstimateReceipt receipt)
    {
        proposal.ZohoEstimateId = receipt.Id;
        proposal.EstimateNumber = LevantamientoSurveyService.Clip(receipt.Number, 120);
        proposal.ZohoStatus = LevantamientoSurveyService.Clip(receipt.Status, 40);
        proposal.ZohoCustomerName = LevantamientoSurveyService.Clip(receipt.CustomerName, 200);
        proposal.UpdatedAt = DateTime.UtcNow;
    }
}
