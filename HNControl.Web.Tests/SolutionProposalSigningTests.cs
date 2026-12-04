using System.Security.Cryptography;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;
using static ClientCommunicationTests;

internal static class SolutionProposalSigningTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var client = new Client { Name = "Empresa de prueba", ClientCode = "HN-PR", LegalRepresentative = "Representante", Email = "cliente@example.test" };
        var signer = new ClientContact { Client = client, Name = "Persona firmante", Email = "contacto@example.test" };
        var copy = new ClientContact { Client = client, Name = "Copia", Email = "copia@example.test" };
        var survey = new LevantamientoSurvey { Client = client, ExternalId = "prueba-firma", Status = LevantamientoSurveyStatus.Feasible, DecidedAt = DateTime.UtcNow };
        using var source = new PdfDocument();
        source.AddPage();
        using var sourceStream = new MemoryStream();
        source.Save(sourceStream, false);
        var sourcePdf = sourceStream.ToArray();
        var proposal = new SolutionProposal { Survey = survey, Client = client, ZohoEstimateId = "9876", EstimateNumber = "EST-0001",
            ZohoStatus = "draft", PdfBytes = sourcePdf, PdfSha256 = Convert.ToHexString(SHA256.HashData(sourcePdf)), SyncedAt = DateTime.UtcNow };
        var provider = new ApplicationUser { Id = "hn-demo", UserName = "Firma HN", Email = "hn@example.test" };
        db.AddRange(signer, copy, provider, proposal, new SystemConfiguration { DocumentNotificationEmails = "operaciones@example.test" });
        await db.SaveChangesAsync();
        var selection = new ClientContactSelection { PrimaryContactId = signer.Id, CopyContactIds = [copy.Id] };
        var mail = new RecordingEmail();
        var signing = new ProposalSigningService(db, new MemoryFiles(), mail, new DocumentNotificationRecipients(db));
        try { await signing.PrepareInvitationAsync(proposal.Id, selection, true, proposal.PdfSha256); check(false, "Debe rechazar un borrador de Zoho"); }
        catch (InvalidOperationException) { check(proposal.SigningIssuedAt == null, "Propuestas: un borrador de Zoho no se puede enviar a firma"); }
        proposal.ZohoStatus = "sent";
        await db.SaveChangesAsync();
        try { await signing.PrepareInvitationAsync(proposal.Id, selection, false, proposal.PdfSha256); check(false, "Debe confirmar el origen correcto"); }
        catch (InvalidOperationException) { check(proposal.SigningIssuedAt == null, "Propuestas: requiere revisar y confirmar el expediente antes de emitir"); }
        try { await signing.PrepareInvitationAsync(proposal.Id, selection, true, new string('0', 64)); check(false, "La huella anterior debe rechazarse"); }
        catch (InvalidOperationException) { check(proposal.SigningIssuedAt == null, "Propuestas: deniega emitir un documento actualizado después de su revisión"); }
        await signing.PrepareInvitationAsync(proposal.Id, selection, true, proposal.PdfSha256);
        var issuedToken = proposal.SigningToken!;
        await signing.SendInvitationAsync(proposal.Id, token => "https://example.test/firmar/" + token);
        check(ProposalSigningService.CanRead(proposal, DateTime.UtcNow) && mail.Messages.Single().To == signer.Email
            && mail.Messages.Single().Cc.Count == 0 && mail.Bodies.Single().Contains(issuedToken),
            "Propuestas: liga individual al firmante y sin copias del acceso de firma");
        check(!ProposalSigningService.CanRead(proposal, proposal.SigningTokenExpiresAt!.Value), "Propuestas: la liga vence en la fecha registrada");
        signer.Email = "nuevo@example.test";
        await db.SaveChangesAsync();
        var png = "data:image/png;base64," + Convert.ToBase64String(File.ReadAllBytes("HNControl.Web.Tests/Fixtures/contract-signature.png"));
        try { await signing.SignProviderAsync(proposal.Id, provider.Id, png, true); check(false, "Falta la firma del cliente"); }
        catch (InvalidOperationException) { check(!proposal.IsFullySigned, "Propuestas: la contrafirma requiere primero al cliente"); }
        try { await signing.SignClientAsync(proposal.Id, issuedToken, png, false); check(false, "Falta aceptación explícita del cliente"); }
        catch (InvalidOperationException) { check(proposal.ClientSignedAt == null, "Propuestas: la firma exige consentimiento explícito"); }
        await signing.SignClientAsync(proposal.Id, issuedToken, png, true);
        check(proposal.ClientSignedAt.HasValue && !ProposalSigningService.CanCreateContract(proposal), "Propuestas: una firma no habilita el contrato");
        await signing.SignProviderAsync(proposal.Id, provider.Id, png, true);
        var signedPdf = await signing.FinalPdfAsync(proposal);
        using var result = PdfReader.Open(new MemoryStream(signedPdf), PdfDocumentOpenMode.Import);
        check(ProposalSigningService.CanCreateContract(proposal) && result.PageCount >= 2 && proposal.PdfBytes!.SequenceEqual(sourcePdf),
            "Propuestas: doble firma conserva el PDF original y genera el respaldo con hoja de firmas");
        mail.Fail = true;
        try { await signing.SendConfirmationAsync(proposal.Id); check(false, "Debe informar error SMTP"); }
        catch (InvalidOperationException) { check(proposal.IsFullySigned && proposal.SigningConfirmationSentAt == null, "Propuestas: el correo fallido no revierte la firma ni su PDF"); }
        mail.Fail = false;
        await signing.SendConfirmationAsync(proposal.Id);
        await signing.SendConfirmationAsync(proposal.Id);
        check(mail.Messages.Count == 2 && mail.Messages[^1].To == "contacto@example.test" && mail.Messages[^1].Attachment!.SequenceEqual(signedPdf)
            && mail.Messages[^1].Cc.SequenceEqual(new[] { copy.Email, "operaciones@example.test" }),
            "Propuestas: confirma con copia firmada, destinatarios guardados y sin duplicar el correo final");

        var contract = new ClientServiceContract { Client = client, Label = "Servicio de prueba" };
        var legal = new ClientLegalDocument { Client = client, ClientServiceContract = contract, PublicToken = "contract-test",
            SignedAt = DateTime.UtcNow, Status = ClientLegalDocumentStatus.SentForSignature };
        proposal.ClientServiceContract = contract;
        db.Add(legal);
        await db.SaveChangesAsync();
        check(!await ProposalSigningService.HasSignedContractAsync(db, proposal), "Propuestas: un contrato con una firma no habilita el proyecto");
        legal.ProviderSignedAt = DateTime.UtcNow;
        legal.Status = ClientLegalDocumentStatus.Signed;
        legal.SignatureStoragePath = "cliente.png";
        legal.ProviderSignatureStoragePath = "hn.png";
        legal.PdfGeneratedAt = legal.SignedAt;
        legal.PdfStoragePath = "contrato.pdf";
        await db.SaveChangesAsync();
        check(!await ProposalSigningService.HasSignedContractAsync(db, proposal), "Propuestas: un PDF anterior a la segunda firma no habilita el proyecto");
        legal.PdfGeneratedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        check(await ProposalSigningService.HasSignedContractAsync(db, proposal), "Propuestas: contrato con ambas firmas y PDF final habilita el proyecto");
        var wrongClient = new Client { Name = "Empresa ajena", ClientCode = "HN-AJENA" };
        legal.Client = wrongClient;
        db.Add(wrongClient);
        await db.SaveChangesAsync();
        check(!await ProposalSigningService.HasSignedContractAsync(db, proposal), "Propuestas: un documento registrado a otro cliente no habilita el proyecto");
    }
}
