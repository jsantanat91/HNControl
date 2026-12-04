using System.Buffers.Binary;
using System.Security.Cryptography;
using HNControl.Web.Data;
using HNControl.Web.Models;
using Microsoft.EntityFrameworkCore;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using static HNControl.Web.Services.ClientCommunicationTemplates;

namespace HNControl.Web.Services;

public sealed class ProposalSigningService(ApplicationDbContext db, IFileStorage storage,
    IEmailSender email, DocumentNotificationRecipients recipients)
{
    public static bool CanRead(SolutionProposal proposal, DateTime utcNow) => proposal.VoidedAt == null
        && proposal.SigningIssuedAt.HasValue && proposal.SigningTokenExpiresAt > utcNow;

    public static bool IsZohoReady(string? status) => (status ?? "").Trim().ToLowerInvariant() is "sent" or "accepted";

    public static bool CanCreateContract(SolutionProposal proposal) => proposal.VoidedAt == null && proposal.IsFullySigned;

    public static Task<bool> HasSignedContractAsync(ApplicationDbContext context, SolutionProposal proposal) =>
        proposal.ClientServiceContractId is not Guid id ? Task.FromResult(false) : context.ClientLegalDocuments.AnyAsync(x =>
            x.ClientId == proposal.ClientId && x.ClientServiceContractId == id && x.DocumentType == ClientLegalDocumentType.Contract
            && x.Status == ClientLegalDocumentStatus.Signed && x.SignedAt != null && x.ProviderSignedAt != null
            && x.SignatureStoragePath != null && x.SignatureStoragePath != ""
            && x.ProviderSignatureStoragePath != null && x.ProviderSignatureStoragePath != ""
            && x.PdfStoragePath != null && x.PdfStoragePath != "" && x.PdfGeneratedAt >= x.SignedAt && x.PdfGeneratedAt >= x.ProviderSignedAt);

    public async Task PrepareInvitationAsync(Guid id, ClientContactSelection selection, bool confirmRevision, string? expectedPdfSha256)
    {
        var proposal = await LoadForChangeAsync(id);
        if (proposal.VoidedAt.HasValue || proposal.ClientSignedAt.HasValue)
            throw new InvalidOperationException("La propuesta ya fue firmada o anulada.");
        if (!IsZohoReady(proposal.ZohoStatus))
            throw new InvalidOperationException("La estimación debe figurar como enviada o aceptada en Zoho Books.");
        if (proposal.SigningIssuedAt == null)
        {
            if (!confirmRevision)
                throw new InvalidOperationException("Confirma que revisaste el PDF y corresponde al cliente indicado.");
            if (string.IsNullOrWhiteSpace(expectedPdfSha256) || !string.Equals(expectedPdfSha256, proposal.PdfSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("El PDF cambió desde que abriste la propuesta. Descarga y revisa la versión actual antes de emitir.");
            if (proposal.Client == null || !proposal.Client.IsActive || proposal.Client.IsTemporaryLead)
                throw new InvalidOperationException("Vincula primero un cliente activo y formaliza su registro.");
            var pdf = OriginalPdf(proposal);
            using var source = PdfReader.Open(new MemoryStream(pdf), PdfDocumentOpenMode.Import);
            if (source.PageCount == 0) throw new InvalidOperationException("La estimación no contiene páginas para firmar.");
            // Persist the fallback recipient too, so changes to the directory cannot replace the signer.
            selection.Configured = true;
            proposal.NotificationContactsJson = await ClientContactRouting.CaptureAsync(db, proposal.ClientId, selection,
                proposal.NotificationContactsJson);
            proposal.SigningIssuedAt = DateTime.UtcNow;
        }
        if (proposal.SigningTokenExpiresAt <= DateTime.UtcNow || string.IsNullOrEmpty(proposal.SigningToken))
        {
            proposal.SigningToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
            proposal.SigningTokenExpiresAt = DateTime.UtcNow.AddMonths(2);
            proposal.SigningEmailSentAt = null;
        }
        proposal.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    public async Task SendInvitationAsync(Guid id, Func<string, string> buildUrl)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        var proposal = await LockAsync(id);
        if (!CanRead(proposal, DateTime.UtcNow) || !IsZohoReady(proposal.ZohoStatus) || proposal.ClientSignedAt.HasValue || string.IsNullOrEmpty(proposal.SigningToken))
            throw new InvalidOperationException("La propuesta no tiene una liga activa para firma.");
        var route = ReadRoute(proposal);
        var url = E(buildUrl(proposal.SigningToken));
        // La liga de aceptación se envía sólo al contacto que puede firmar.
        await email.SendAsync(route.Primary.Email, $"Revisar y firmar propuesta {proposal.EstimateNumber}", Layout("Propuesta de solución", $"""
            <p>Hola, <strong>{E(route.Primary.Name)}</strong>.</p>
            <p>Consulta la propuesta {E(proposal.EstimateNumber)} y confirma tu aceptación con una firma electrónica. Posteriormente HN Solutions registrará su firma para continuar con el contrato.</p>
            <p><a href="{url}" style="display:inline-block;background:#086db4;color:#fff;padding:10px 16px;border-radius:5px">Revisar y firmar propuesta</a></p>
            """, "Equipo comercial"));
        proposal.SigningEmailSentAt = DateTime.UtcNow;
        proposal.UpdatedAt = proposal.SigningEmailSentAt.Value;
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    public async Task SignClientAsync(Guid id, string token, string? dataUrl, bool accepted)
    {
        var proposal = await LoadForChangeAsync(id);
        if (!CanRead(proposal, DateTime.UtcNow) || proposal.SigningToken != token)
            throw new InvalidOperationException("La liga para firmar ya no está disponible.");
        if (proposal.ClientSignedAt.HasValue) return;
        if (!IsZohoReady(proposal.ZohoStatus)) throw new InvalidOperationException("La estimación ya no está disponible para firma. Solicita una propuesta actualizada.");
        if (!accepted) throw new InvalidOperationException("Confirma que revisaste la propuesta y aceptas firmarla.");
        _ = ReadRoute(proposal);
        _ = OriginalPdf(proposal);
        var signature = ParseSignature(dataUrl);
        var (path, _, _) = await storage.SaveBytesAsync(signature, StorageFolder(proposal), $"cliente_{Guid.NewGuid():N}.png", "image/png");
        proposal.ClientSignaturePath = path;
        proposal.ClientSignedAt = DateTime.UtcNow;
        proposal.UpdatedAt = proposal.ClientSignedAt.Value;
        await SaveWithCleanupAsync(path);
    }

    public async Task SignProviderAsync(Guid id, string? userId, string? dataUrl, bool accepted)
    {
        var proposal = await LoadForChangeAsync(id);
        if (proposal.VoidedAt.HasValue || !proposal.ClientSignedAt.HasValue || string.IsNullOrWhiteSpace(proposal.ClientSignaturePath))
            throw new InvalidOperationException("La propuesta no está activa o falta la firma del cliente.");
        if (proposal.IsFullySigned) return;
        if (!IsZohoReady(proposal.ZohoStatus)) throw new InvalidOperationException("La estimación ya no está disponible para contrafirma. Revisa su estado en Zoho Books.");
        if (!accepted) throw new InvalidOperationException("Confirma la aceptación en representación de HN Solutions.");
        var account = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == userId);
        if (account == null || !IsEmail(account.Email))
            throw new InvalidOperationException("La cuenta que firma debe tener un correo válido.");
        var displayName = await db.EmployeeProfiles.AsNoTracking().Where(x => x.UserId == userId).Select(x => x.FullName).FirstOrDefaultAsync();
        var providerName = LevantamientoSurveyService.Clip(string.IsNullOrWhiteSpace(displayName) ? account.UserName ?? account.Email : displayName, 200);
        var signature = ParseSignature(dataUrl);
        var clientSignature = await ReadStoredBytesAsync(proposal.ClientSignaturePath, "firma-cliente.png");
        var now = DateTime.UtcNow;
        var final = BuildSignedPdf(proposal, ReadRoute(proposal).Primary, clientSignature, signature, providerName, account.Email!, now);
        var files = new List<string>();
        try
        {
            var (signaturePath, _, _) = await storage.SaveBytesAsync(signature, StorageFolder(proposal), $"hn_{Guid.NewGuid():N}.png", "image/png");
            files.Add(signaturePath);
            var (pdfPath, _, _) = await storage.SaveBytesAsync(final, StorageFolder(proposal), $"propuesta_firmada_{Guid.NewGuid():N}.pdf", "application/pdf");
            files.Add(pdfPath);
            proposal.ProviderSignedByName = providerName;
            proposal.ProviderSignedByEmail = account.Email;
            proposal.ProviderSignedByUserId = account.Id;
            proposal.ProviderSignaturePath = signaturePath;
            proposal.ProviderSignedAt = now;
            proposal.SignedPdfPath = pdfPath;
            proposal.SignedPdfSha256 = Hash(final);
            proposal.UpdatedAt = now;
        }
        catch
        {
            foreach (var path in files) await storage.DeleteIfExistsAsync(path);
            throw;
        }
        await SaveWithCleanupAsync(files.ToArray());
    }

    public async Task SendConfirmationAsync(Guid id)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        var proposal = await LockAsync(id);
        if (!CanCreateContract(proposal)) throw new InvalidOperationException("Faltan las firmas de ambas partes.");
        if (!proposal.SigningConfirmationSentAt.HasValue)
        {
            var route = ReadRoute(proposal);
            var copies = ClientContactRouting.Copies(route, await recipients.GetAsync());
            await email.SendAsync(route.Primary.Email, $"Propuesta firmada: {proposal.EstimateNumber}", Layout("Propuesta firmada", $"""
                <p>Hola, <strong>{E(route.Primary.Name)}</strong>.</p>
                <p>Adjuntamos la propuesta {E(proposal.EstimateNumber)} con la aceptación del cliente y la firma de HN Solutions.</p>
                <p>El contrato de servicio seguirá su propio proceso de revisión y firma.</p>
                """, "Equipo comercial"), await FinalPdfAsync(proposal), FileName(proposal, signed: true), "application/pdf", copies);
            proposal.SigningConfirmationSentAt = DateTime.UtcNow;
            proposal.UpdatedAt = proposal.SigningConfirmationSentAt.Value;
            await db.SaveChangesAsync();
        }
        await transaction.CommitAsync();
    }

    public static string FileName(SolutionProposal proposal, bool signed) => $"Propuesta-{proposal.Id:N}{(signed ? "-firmada" : "")}.pdf";

    public static byte[] OriginalPdf(SolutionProposal proposal)
    {
        if (proposal.PdfBytes is not { Length: > 5 } bytes || !bytes.AsSpan().StartsWith("%PDF-"u8))
            throw new InvalidOperationException("Sincroniza primero el PDF de Zoho Books.");
        if (!string.Equals(Hash(bytes), proposal.PdfSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("El PDF almacenado no coincide con la revisión registrada.");
        return bytes;
    }

    public async Task<byte[]> FinalPdfAsync(SolutionProposal proposal)
    {
        if (!proposal.IsFullySigned) throw new InvalidOperationException("El PDF firmado aún no está disponible.");
        var bytes = await ReadStoredBytesAsync(proposal.SignedPdfPath!, FileName(proposal, signed: true));
        if (!string.Equals(Hash(bytes), proposal.SignedPdfSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("El PDF firmado no coincide con el registro de integridad.");
        return bytes;
    }

    private Task<SolutionProposal> LoadForChangeAsync(Guid id) => db.SolutionProposals.Include(x => x.Client)
        .SingleAsync(x => x.Id == id);

    private async Task<SolutionProposal> LockAsync(Guid id)
    {
        var source = db.Database.IsNpgsql()
            ? db.SolutionProposals.FromSqlInterpolated($"SELECT * FROM \"SolutionProposals\" WHERE \"Id\" = {id} FOR UPDATE")
            : db.SolutionProposals.Where(x => x.Id == id);
        var proposal = await source.SingleAsync();
        await db.Entry(proposal).ReloadAsync();
        return proposal;
    }

    private async Task SaveWithCleanupAsync(params string[] artifacts)
    {
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateConcurrencyException)
        {
            foreach (var path in artifacts) await storage.DeleteIfExistsAsync(path);
            throw;
        }
    }

    private static ClientContactRoute ReadRoute(SolutionProposal proposal) =>
        ClientContactRouting.Read(proposal.NotificationContactsJson) is { } route && route.ClientId == proposal.ClientId
            ? route : throw new InvalidOperationException("No se encontró el contacto designado para esta revisión.");

    private static byte[] ParseSignature(string? dataUrl)
    {
        var bytes = SignatureDataUrl.ParsePng(dataUrl);
        if (bytes == null) throw new InvalidOperationException("Dibuja una firma válida antes de continuar.");
        var width = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
        var height = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
        if (!bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8) || width <= 0 || height <= 0 || (long)width * height > 16_000_000)
            throw new InvalidOperationException("La imagen de firma no tiene un tamaño admitido.");
        using var decoded = SixLabors.ImageSharp.Image.Load(bytes);
        return bytes;
    }

    private static string StorageFolder(SolutionProposal proposal) => $"solution-proposals/{proposal.Id:N}";
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private async Task<byte[]> ReadStoredBytesAsync(string path, string name)
    {
        var (stream, _, _) = await storage.OpenAsync(path, name);
        await using var contents = stream;
        using var buffer = new MemoryStream();
        await contents.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    private static byte[] BuildSignedPdf(SolutionProposal proposal, RoutedContact client, byte[] clientSignature,
        byte[] providerSignature, string providerName, string providerEmail, DateTime providerSignedAt)
    {
        var appendix = Document.Create(container => container.Page(page =>
        {
            page.Size(PageSizes.Letter);
            page.Margin(48);
            page.DefaultTextStyle(style => style.FontSize(11).FontColor("#172c45"));
            page.Content().Column(col =>
            {
                col.Spacing(12);
                col.Item().Text("HN Solutions").FontSize(12).SemiBold();
                col.Item().Text("Registro de aceptación de la propuesta").FontSize(25).SemiBold();
                col.Item().Text($"Estimación de Zoho Books: {proposal.EstimateNumber}");
                col.Item().Text($"Identificador de revisión: {proposal.Id:D}");
                col.Item().Text("Las firmas documentan la aceptación de la propuesta adjunta. El contrato de servicio se emite y firma por separado.");
                col.Item().Text("Huella SHA-256 del PDF original de Zoho Books:").SemiBold();
                col.Item().Text(proposal.PdfSha256 ?? "").FontSize(9);
                col.Item().PaddingTop(8).Element(x => SignatureBlock(x, "Cliente", client.Name, client.Email, proposal.ClientSignedAt!.Value, clientSignature));
                col.Item().Element(x => SignatureBlock(x, "HN Solutions", providerName, providerEmail, providerSignedAt, providerSignature));
            });
        })).GeneratePdf();

        using var output = new PdfDocument();
        using var originalDoc = PdfReader.Open(new MemoryStream(OriginalPdf(proposal)), PdfDocumentOpenMode.Import);
        using var signatureDoc = PdfReader.Open(new MemoryStream(appendix), PdfDocumentOpenMode.Import);
        foreach (var page in originalDoc.Pages) output.AddPage(page);
        foreach (var page in signatureDoc.Pages) output.AddPage(page);
        using var result = new MemoryStream();
        output.Save(result, false);
        return result.ToArray();
    }

    private static void SignatureBlock(IContainer container, string title, string name, string email, DateTime signedAt, byte[] signature) =>
        container.ShowEntire().Border(1).BorderColor("#dbe5ef").Padding(12).Column(col =>
        {
            col.Spacing(3);
            col.Item().Text(title).SemiBold();
            col.Item().Text(name);
            col.Item().Text(email).FontSize(10);
            col.Item().Text($"{AppTime.ToMx(signedAt):dd/MM/yyyy HH:mm:ss} · Hora de Ciudad de México").FontSize(10);
            col.Item().Height(70).Image(signature).FitArea();
        });
}
