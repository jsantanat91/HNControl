using System.Text.Json;
using System.Text.RegularExpressions;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PdfSharpCore.Pdf.IO;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

internal static class ProjectHandoverTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var ct = CancellationToken.None;
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        var issuer = new ApplicationUser { Id = "firma-hn", UserName = "ana@example.test", Email = "ana@example.test" };
        var team = new EmployeeProfile { UserId = issuer.Id, FullName = "Ana López", IsActive = true };
        var client = new Client { Name = "Cliente ficticio" };
        var project = new Project { Client = client, Title = "Proyecto de prueba", Objective = "Entregar un enlace", Scope = "Conexión de prueba", AssignedEmployee = team };
        var stakeholder = new ProjectStakeholder(Guid.NewGuid(), "Tomás Ramírez", "Cliente", "tomas@example.test");
        var workspace = new ProjectWorkspace
        {
            Project = project, ProjectId = project.Id, Charter = "Definición del proyecto de prueba",
            StakeholdersJson = JsonSerializer.Serialize(new[] { stakeholder })
        };
        db.AddRange(issuer, project, workspace);
        await db.SaveChangesAsync(ct);

        var transport = new TestTransport();
        var service = new ProjectHandoverService(db, transport);
        transport.CheckBeforeSend = async token => check(await service.ReadPublicAsync(token, ct) != null, "Liga activa antes del envío SMTP");
        var signature = "data:image/png;base64," + Convert.ToBase64String(await File.ReadAllBytesAsync("HNControl.Web.Tests/Fixtures/contract-signature.png", ct));
        var current = await service.CurrentScopeAsync(project, ct);
        var charterScope = await service.CurrentScopeAsync(project, ct, ProjectHandoverService.Charter);
        check(current.Sha256 == null && charterScope.Sha256 != null, "Acta de inicio lista antes del checklist de entrega");
        var charterId = await service.IssueAsync(project.Id, issuer.Id, charterScope.Sha256, ct, ProjectHandoverService.Charter);

        string PublicUrl(string token) => $"https://example.test/Public/ProjectHandoverSign/{token}";
        async Task SignBothAsync(ProjectHandoverService.RevisionRow row)
        {
            check(row is { Number: 1, Signers.Count: 2 } && row.Signers.Any(s => s.Provider), "Revisión 1 congela cliente y representante HN");
            foreach (var signer in row.Signers)
            {
                await service.SendInvitationAsync(project.Id, row.Id, signer.Id, false, PublicUrl, "QA", ct);
                await service.SendInvitationAsync(project.Id, row.Id, signer.Id, false, PublicUrl, "QA", ct);
            }
            foreach (var signer in row.Signers)
                await service.SignAsync(transport.LatestToken(signer.Email), signature, true, ct);
        }
        var firstCharter = (await service.ListAsync(project.Id, ct, ProjectHandoverService.Charter)).Single();
        await SignBothAsync(firstCharter);
        check(transport.AttemptedTokens.Count == 2, "Reintentar el envío inicial no duplica una invitación registrada");
        var signedCharter = await service.ReadPdfAsync(charterId, project.Id, true, ct);
        check(signedCharter != null && signedCharter.Name == "Acta-inicio-r01-firmada.pdf", "Acta de inicio se descarga firmada");

        var checklist = new ProjectGoLive
        {
            ExternalOrderEvidence = "OS anterior firmada, folio DEMO", Evidence = "Entrega registrada", OrderSent = true, WelcomeSent = true,
            BillingReady = true, InventoryReady = true, SupportReady = true
        };
        workspace.GoLiveJson = JsonSerializer.Serialize(checklist);
        await db.SaveChangesAsync(ct);
        check(!await ProjectHandoverService.IsReadyToCloseAsync(db, project, workspace, checklist, ct), "Acta de inicio firmada no habilita Go Live");
        current = await service.CurrentScopeAsync(project, ct);
        var actId = await service.IssueAsync(project.Id, issuer.Id, current.Sha256, ct);
        var delivery = (await service.ListAsync(project.Id, ct)).Single();
        var localSigner = delivery.Signers.Single(s => s.Provider);
        var clientSigner = delivery.Signers.Single(s => !s.Provider);
        await service.SendInvitationAsync(project.Id, actId, clientSigner.Id, false, PublicUrl, "QA", ct);
        var oldToken = transport.LatestToken(clientSigner.Email);
        await service.SendInvitationAsync(project.Id, actId, clientSigner.Id, true, PublicUrl, "QA", ct);
        check(await service.ReadPublicAsync(oldToken, ct) == null, "Reenvío usa una liga nueva e invalida la anterior");
        var fresh = transport.LatestToken(clientSigner.Email);
        using (var blank = new Image<Rgba32>(600, 300))
        using (var png = new MemoryStream())
        {
            blank.SaveAsPng(png);
            var accepted = true;
            try { await service.SignAsync(fresh, "data:image/png;base64," + Convert.ToBase64String(png.ToArray()), true, ct); }
            catch (InvalidOperationException) { accepted = false; }
            check(!accepted && (await service.ReadPublicAsync(fresh, ct))?.Signed == null, "Un PNG sin trazo no se registra como firma");
        }
        await service.SignAsync(fresh, signature, true, ct);
        await service.SignAsync(fresh, signature, true, ct);
        check(!await ProjectHandoverService.IsReadyToCloseAsync(db, project, workspace, checklist, ct), "La entrega requiere todas las firmas");
        transport.FailFor = localSigner.Email;
        try { await service.SendInvitationAsync(project.Id, actId, localSigner.Id, false, PublicUrl, "QA", ct); }
        catch (IOException) { }
        var uncertain = (await service.ListAsync(project.Id, ct)).Single().Signers.Single(s => s.Provider);
        transport.FailFor = null;
        var attempts = transport.AttemptedTokens.Count;
        await service.SendInvitationAsync(project.Id, actId, localSigner.Id, false, PublicUrl, "QA", ct);
        check(uncertain.Attempted.HasValue && uncertain.Notified == null && transport.AttemptedTokens.Count == attempts,
            "Un envío incierto queda registrado y el lote inicial no lo duplica");
        await service.SignAsync(transport.LatestToken(localSigner.Email), signature, true, ct);
        var original = (await service.ReadPdfAsync(actId, project.Id, false, ct))!;
        var final = (await service.ReadPdfAsync(actId, project.Id, true, ct))!;
        using var source = PdfReader.Open(new MemoryStream(original.Bytes), PdfDocumentOpenMode.Import);
        using var complete = PdfReader.Open(new MemoryStream(final.Bytes), PdfDocumentOpenMode.Import);
        check(complete.PageCount > source.PageCount && original.Sha256 != final.Sha256 &&
            await ProjectHandoverService.IsReadyToCloseAsync(db, project, workspace, checklist, ct), "Go Live habilitado por todas las firmas con PDF y huellas");
        check(await service.ReadPdfAsync(actId, Guid.NewGuid(), true, ct) == null, "PDF privado a su expediente");
        await service.SendConfirmationAsync(project.Id, actId, localSigner.Id, "QA", ct);
        await service.SendConfirmationAsync(project.Id, actId, localSigner.Id, "QA", ct);
        check(transport.Attachments == 1, "La distribución de la copia firmada queda registrada");

        workspace.StakeholdersJson = JsonSerializer.Serialize(new[] { stakeholder with { Role = "Representante del cliente" } });
        await db.SaveChangesAsync(ct);
        check(!await ProjectHandoverService.IsReadyToCloseAsync(db, project, workspace, checklist, ct), "Cambiar interesados requiere una nueva revisión firmada");
        current = await service.CurrentScopeAsync(project, ct);
        await service.IssueAsync(project.Id, issuer.Id, current.Sha256, ct);
        var revisions = await service.ListAsync(project.Id, ct);
        check(revisions.Count == 2 && revisions[0].Number == 2 && revisions[0].Completed == null && revisions[1].Superseded.HasValue &&
            (await service.ReadPdfAsync(actId, project.Id, true, ct))?.Sha256 == final.Sha256,
            "La revisión anterior y su PDF firmado permanecen en el historial");

        workspace.StakeholdersJson = JsonSerializer.Serialize(new[] { stakeholder with { Email = issuer.Email! } });
        await db.SaveChangesAsync(ct);
        current = await service.CurrentScopeAsync(project, ct);
        var identityAccepted = true;
        try { await service.IssueAsync(project.Id, issuer.Id, current.Sha256, ct); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("otro nombre", StringComparison.Ordinal)) { identityAccepted = false; }
        check(!identityAccepted && (await service.ListAsync(project.Id, ct)).Count == 2,
            "Un interesado con el correo del emisor y otro nombre no puede representar a HN");
    }

    private sealed class TestTransport : IEmailSender
    {
        public List<(string Address, string Token)> AttemptedTokens { get; } = [];
        public Func<string, Task>? CheckBeforeSend { get; set; }
        public string? FailFor { get; set; }
        public int Attachments { get; private set; }
        public string LatestToken(string address) => AttemptedTokens.Last(x => x.Address == address).Token;

        public async Task SendAsync(string toEmail, string subject, string htmlBody, byte[]? attachmentBytes = null,
            string? attachmentName = null, string? attachmentContentType = null, IReadOnlyCollection<string>? ccEmails = null)
        {
            if (attachmentBytes != null) { Attachments++; return; }
            var token = Regex.Match(htmlBody, "[a-f0-9]{64}").Value;
            AttemptedTokens.Add((toEmail, token));
            if (CheckBeforeSend != null) await CheckBeforeSend(token);
            if (toEmail == FailFor) throw new IOException("SMTP de prueba interrumpido");
        }
    }
}
