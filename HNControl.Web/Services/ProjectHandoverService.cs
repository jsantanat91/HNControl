using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HNControl.Web.Data;
using HNControl.Web.Models;
using Microsoft.EntityFrameworkCore;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;
using static HNControl.Web.Services.ClientCommunicationTemplates;

namespace HNControl.Web.Services;

public sealed class ProjectHandoverService(ApplicationDbContext db, IEmailSender email)
{
    public const string SignatureConsent = "Revisé el acta de entrega y confirmo electrónicamente mi aceptación de esta revisión.";
    public const string CharterConsent = "Revisé el acta de inicio y confirmo electrónicamente mi aceptación de esta revisión.";
    public const string Handover = "entrega";
    public const string Charter = "inicio";
    public const int MaximumSigners = 51;
    public static string Title(string kind) => kind == Charter ? "Acta de inicio" : "Acta de entrega";
    public sealed record ScopeCheck(string? Sha256, string? Error);
    public sealed record SignerRow(Guid Id, string Name, string Role, string Email, bool Provider, DateTime? Attempted, DateTime? Notified,
        DateTime? Expires, DateTime? Signed, DateTime? Confirmed, DateTime? ReminderSent);
    public sealed record RevisionRow(Guid Id, int Number, string ScopeSha256, DateTime Issued, DateTime? Completed,
        DateTime? Superseded, string OriginalSha256, string? FinalSha256, List<SignerRow> Signers);
    public sealed record PublicSignature(Guid Id, int Number, string Kind, string Project, string Name, string Role,
        DateTime? Signed, bool IsComplete, bool IsSuperseded, string OriginalSha256);
    public sealed record PdfFile(byte[] Bytes, string Name, string Sha256);

    public Task<List<RevisionRow>> ListAsync(Guid projectId, CancellationToken ct, string kind = Handover) => db.Set<ProjectHandover>().AsNoTracking()
        .Where(h => h.ProjectId == projectId && h.Kind == kind).OrderByDescending(h => h.Number)
        .Select(h => new RevisionRow(h.Id, h.Number, h.ScopeSha256, h.IssuedAt, h.CompletedAt, h.SupersededAt,
            h.OriginalPdfSha256, h.FinalPdfSha256, h.Signers.OrderByDescending(s => s.RepresentsProvider).ThenBy(s => s.Name)
                .Select(s => new SignerRow(s.Id, s.Name, s.Role, s.Email, s.RepresentsProvider, s.InvitationAttemptedAt, s.InvitationSentAt,
                    s.TokenExpiresAt, s.SignedAt, s.ConfirmationSentAt,
                    db.Set<ProjectReminderDispatch>().Where(d => d.Kind == ProjectReminderService.Signature && d.SubjectId == s.Id)
                        .Max(d => d.SentAt))).ToList()))
        .ToListAsync(ct);

    public async Task<ScopeCheck> CurrentScopeAsync(Project project, CancellationToken ct, string kind = Handover)
    {
        var workspace = await db.Set<ProjectWorkspace>().AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == project.Id, ct);
        if (workspace == null) return new(null, "Completa el expediente del proyecto antes de emitir el acta.");
        var (scope, error) = await ScopeAsync(db, project, workspace, kind == Handover ? workspace.GetGoLive() : null, ct);
        return new(scope == null ? null : Hash(JsonSerializer.SerializeToUtf8Bytes(scope)), error);
    }

    public static async Task<bool> IsReadyToCloseAsync(ApplicationDbContext db, Project project, ProjectWorkspace workspace,
        ProjectGoLive goLive, CancellationToken ct)
    {
        var (scope, _) = await ScopeAsync(db, project, workspace, goLive, ct);
        if (scope == null) return false;
        var fingerprint = Hash(JsonSerializer.SerializeToUtf8Bytes(scope));
        return await db.Set<ProjectHandover>().AsNoTracking().AnyAsync(h => h.ProjectId == project.Id && h.Kind == Handover && h.SupersededAt == null
            && h.ScopeSha256 == fingerprint && h.CompletedAt != null && h.FinalPdfSha256 != null && h.FinalPdf != null
            && h.Signers.Any(s => s.RepresentsProvider) && h.Signers.Any(s => !s.RepresentsProvider)
            && !h.Signers.Any(s => s.SignedAt == null || s.SignatureSha256 == null), ct);
    }

    public async Task<Guid> IssueAsync(Guid projectId, string? actorId, string? expectedScopeSha256, CancellationToken ct, string kind = Handover)
    {
        if (kind is not (Handover or Charter)) throw new InvalidOperationException("El tipo de acta no es válido.");
        if (string.IsNullOrWhiteSpace(expectedScopeSha256)) throw new InvalidOperationException("Revisa el expediente antes de emitir el acta.");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var projectQuery = db.Database.IsNpgsql()
            ? db.Projects.FromSqlInterpolated($"SELECT * FROM \"Projects\" WHERE \"Id\" = {projectId} FOR UPDATE")
            : db.Projects.Where(x => x.Id == projectId);
        var project = await projectQuery.AsNoTracking().SingleOrDefaultAsync(ct);
        if (project == null || project.Status != ProjectStatus.Open) throw new InvalidOperationException("Sólo se emiten actas de proyectos abiertos.");
        var workspace = await db.Set<ProjectWorkspace>().AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == projectId, ct)
            ?? throw new InvalidOperationException("Primero completa el expediente del proyecto.");
        var (scope, error) = await ScopeAsync(db, project, workspace, kind == Handover ? workspace.GetGoLive() : null, ct);
        if (scope == null) throw new InvalidOperationException(error);
        var serialized = JsonSerializer.Serialize(scope);
        var hash = Hash(Encoding.UTF8.GetBytes(serialized));
        if (!hash.Equals(expectedScopeSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Cambió el expediente o sus interesados. Revisa la última versión antes de emitir.");
        var latest = await db.Set<ProjectHandover>().Where(x => x.ProjectId == projectId && x.Kind == kind)
            .OrderByDescending(x => x.Number).FirstOrDefaultAsync(ct);
        if (latest is { SupersededAt: null } && latest.ScopeSha256 == hash)
            throw new InvalidOperationException("El acta de este expediente ya fue emitida. Consulta las firmas pendientes.");

        var provider = await ActiveProviderAsync(actorId, ct);
        var listedProvider = scope.Stakeholders.SingleOrDefault(s => s.Email.Equals(provider.Email, StringComparison.OrdinalIgnoreCase));
        if (listedProvider != null && !SameName(listedProvider.Name, provider.Name))
            throw new InvalidOperationException("El correo del representante HN está registrado con otro nombre entre los interesados. Corrige el interesado antes de emitir.");
        if (listedProvider != null && scope.Stakeholders.Count == 1)
            throw new InvalidOperationException("Agrega otro interesado para que también firme el acta junto al representante HN.");
        var signers = scope.Stakeholders.Select(s => new ProjectHandoverSigner
        {
            StakeholderId = s.Id, Name = s.Name, Role = s.Role, Email = s.Email,
            RepresentsProvider = s.Email.Equals(provider.Email, StringComparison.OrdinalIgnoreCase)
        }).ToList();
        if (!signers.Any(x => x.RepresentsProvider)) signers.Add(provider);
        var now = DateTime.UtcNow;
        var record = new ProjectHandover { ProjectId = projectId, Kind = kind, Number = (latest?.Number ?? 0) + 1,
            SnapshotJson = serialized, ScopeSha256 = hash, IssuedAt = now, IssuedByUserId = actorId!, Signers = signers };
        record.OriginalPdf = ProjectHandoverPdf.Render(scope, record, signers);
        record.OriginalPdfSha256 = Hash(record.OriginalPdf);
        if (latest is { SupersededAt: null })
        {
            latest.SupersededAt = now;
            // Persist the retirement first to satisfy the single-current-revision constraint.
            await db.SaveChangesAsync(ct);
        }
        db.Set<ProjectHandover>().Add(record);
        Audit(record.ProjectId, provider.Name, $"{Title(kind)} emitida · revisión {record.Number:00}", now);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return record.Id;
    }

    public async Task SendInvitationAsync(Guid projectId, Guid handoverId, Guid signerId, bool resend,
        Func<string, string> publicUrl, string actor, CancellationToken ct)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var url = E(publicUrl(token)); // Validate the URL before changing any token.
        var hash = TokenHash(token);
        string address;
        string name;
        string title;
        string actTitle;
        int revision;
        await using (var prepare = await db.Database.BeginTransactionAsync(ct))
        {
            var record = await LockAsync(handoverId, ct);
            if (record.ProjectId != projectId || record.SupersededAt.HasValue || record.CompletedAt.HasValue)
                throw new InvalidOperationException("Esta revisión ya no admite invitaciones.");
            var signer = await ReadSignerAsync(handoverId, signerId, ct);
            if (signer.SignedAt.HasValue) throw new InvalidOperationException("Esta firma ya fue registrada.");
            if (!resend && signer.InvitationAttemptedAt.HasValue) return;
            var now = DateTime.UtcNow;
            if (signer.InvitationAttemptedAt > now.AddMinutes(-2) && signer.InvitationSentAt == null)
                throw new InvalidOperationException("Espera a que concluya el intento anterior y revisa si se recibió antes de reenviar.");
            signer.TokenSha256 = hash;
            signer.TokenExpiresAt = now.AddDays(60);
            signer.InvitationAttemptedAt = now;
            signer.InvitationSentAt = null;
            address = signer.Email;
            name = signer.Name;
            title = Snapshot(record).Title;
            actTitle = Title(record.Kind);
            revision = record.Number;
            Audit(projectId, actor, $"Intento de enviar liga · {actTitle} {revision:00} · {name}", now);
            await db.SaveChangesAsync(ct);
            await prepare.CommitAsync(ct);
        }

        // A recipient may open the link while the transport is still reporting the send result.
        await email.SendAsync(address, $"{Subject(title)} · Firma de {actTitle.ToLowerInvariant()}", Layout(actTitle, $"""
            <p>Hola, <strong>{E(name)}</strong>.</p>
            <p>Te invitamos a revisar y firmar el {actTitle.ToLowerInvariant()} del proyecto <strong>{E(title)}</strong> (revisión {revision:00}).</p>
            <p><a href="{url}" style="display:inline-block;background:#086db4;color:#fff;padding:10px 16px;border-radius:5px">Revisar y firmar acta</a></p>
            <p>Tu liga vence en 60 días y es de uso personal.</p>
            """, "Gestión de proyectos"));

        // Preserve the confirmation even if the user closed the request after agreeing to the send.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await using var confirm = await db.Database.BeginTransactionAsync(deadline.Token);
        _ = await LockAsync(handoverId, deadline.Token);
        var current = await ReadSignerAsync(handoverId, signerId, deadline.Token);
        if (current.TokenSha256 == hash)
        {
            current.InvitationSentAt = DateTime.UtcNow;
            current.InvitationCount++;
            Audit(projectId, actor, $"{actTitle} {revision:00} · liga enviada a {name}", current.InvitationSentAt.Value);
            await db.SaveChangesAsync(deadline.Token);
        }
        await confirm.CommitAsync(deadline.Token);
    }

    public async Task<PublicSignature?> ReadPublicAsync(string? token, CancellationToken ct)
    {
        if (!IsToken(token)) return null;
        var hash = TokenHash(token!);
        var now = DateTime.UtcNow;
        var data = await db.Set<ProjectHandoverSigner>().AsNoTracking().Where(x => x.TokenSha256 == hash && x.TokenExpiresAt > now)
            .Select(x => new { x.HandoverId, x.Handover!.Number, x.Handover.Kind, x.Handover.SnapshotJson, x.Name, x.Role, x.SignedAt,
                x.Handover.CompletedAt, x.Handover.SupersededAt, x.Handover.OriginalPdfSha256 }).SingleOrDefaultAsync(ct);
        if (data == null || (data.SupersededAt.HasValue && !data.SignedAt.HasValue)) return null;
        var snapshot = JsonSerializer.Deserialize<ProjectHandoverSnapshot>(data.SnapshotJson)!;
        return new(data.HandoverId, data.Number, data.Kind, snapshot.Title, data.Name, data.Role, data.SignedAt, data.CompletedAt.HasValue,
            data.SupersededAt.HasValue, data.OriginalPdfSha256);
    }

    public async Task SignAsync(string token, string? image, bool accept, CancellationToken ct)
    {
        if (!IsToken(token) || !accept) throw new InvalidOperationException("Confirma que revisaste y aceptas el acta.");
        var tokenHash = TokenHash(token);
        var ids = await db.Set<ProjectHandoverSigner>().AsNoTracking().Where(x => x.TokenSha256 == tokenHash)
            .Select(x => new { x.Id, x.HandoverId }).SingleOrDefaultAsync(ct);
        if (ids == null) throw new InvalidOperationException("La liga ya no está disponible.");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var record = await LockAsync(ids.HandoverId, ct);
        var signer = await ReadSignerAsync(record.Id, ids.Id, ct);
        var now = DateTime.UtcNow;
        if (record.SupersededAt.HasValue || signer.TokenSha256 != tokenHash || signer.TokenExpiresAt is not { } expires || expires <= now)
            throw new InvalidOperationException("La liga ya no está disponible.");
        if (signer.SignedAt.HasValue) return;
        if (!CheckPdf(record.OriginalPdf, record.OriginalPdfSha256))
            throw new InvalidOperationException("El acta almacenada no coincide con su registro de integridad.");
        var signature = ParseSignature(image);
        signer.SignaturePng = signature;
        signer.SignatureSha256 = Hash(signature);
        signer.SignedAt = now;
        Audit(record.ProjectId, signer.Name, $"{Title(record.Kind)} {record.Number:00} · firma registrada", now);

        if (!await db.Set<ProjectHandoverSigner>().AnyAsync(x => x.HandoverId == record.Id && x.Id != signer.Id && x.SignedAt == null, ct))
        {
            var signers = await db.Set<ProjectHandoverSigner>().Where(x => x.HandoverId == record.Id)
                .OrderByDescending(x => x.RepresentsProvider).ThenBy(x => x.Name).ToListAsync(ct);
            if (signers.Any(s => s.SignaturePng == null || Hash(s.SignaturePng) != s.SignatureSha256))
                throw new InvalidOperationException("Una firma no coincide con su registro de integridad.");
            record.FinalPdf = ProjectHandoverPdf.AppendSignatures(record, signers);
            record.FinalPdfSha256 = Hash(record.FinalPdf);
            record.CompletedAt = now;
            Audit(record.ProjectId, signer.Name, $"{Title(record.Kind)} firmada por todas las partes · revisión {record.Number:00}", now);
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task SendConfirmationAsync(Guid projectId, Guid handoverId, Guid signerId, string actor, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var record = await LockAsync(handoverId, ct);
        if (record.ProjectId != projectId || !record.CompletedAt.HasValue || record.FinalPdf == null || record.FinalPdfSha256 == null)
            throw new InvalidOperationException("La revisión no cuenta con el acta firmada.");
        var signer = await ReadSignerAsync(handoverId, signerId, ct);
        if (signer.ConfirmationSentAt.HasValue) return;
        if (!CheckPdf(record.FinalPdf, record.FinalPdfSha256)) throw new InvalidOperationException("El PDF final no coincide con el registro de integridad.");
        var snapshot = Snapshot(record);
        var actTitle = Title(record.Kind);
        await email.SendAsync(signer.Email, $"{Subject(snapshot.Title)} · {actTitle} firmada", Layout($"{actTitle} firmada", $"""
            <p>Hola, <strong>{E(signer.Name)}</strong>.</p>
            <p>Adjuntamos el {actTitle.ToLowerInvariant()} del proyecto {E(snapshot.Title)} (revisión {record.Number:00}), con las firmas y la evidencia digital de su aceptación.</p>
            """, "Gestión de proyectos"), record.FinalPdf, FileName(record.Kind, record.Number, true), "application/pdf");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        signer.ConfirmationSentAt = DateTime.UtcNow;
        Audit(record.ProjectId, actor, $"{actTitle} firmada {record.Number:00} enviada a {signer.Name}", signer.ConfirmationSentAt.Value);
        await db.SaveChangesAsync(deadline.Token);
        await transaction.CommitAsync(deadline.Token);
    }

    public async Task<PdfFile?> ReadPdfAsync(Guid handoverId, Guid? projectId, bool final, CancellationToken ct)
    {
        var doc = await db.Set<ProjectHandover>().AsNoTracking().Where(x => x.Id == handoverId && (!projectId.HasValue || x.ProjectId == projectId.Value))
            .Select(x => new { x.Kind, x.Number, Bytes = final ? x.FinalPdf : x.OriginalPdf, Sha = final ? x.FinalPdfSha256 : x.OriginalPdfSha256 })
            .SingleOrDefaultAsync(ct);
        if (doc?.Bytes == null || doc.Sha == null) return null;
        if (!CheckPdf(doc.Bytes, doc.Sha)) throw new InvalidOperationException("El documento no coincide con su registro de integridad.");
        return new(doc.Bytes, FileName(doc.Kind, doc.Number, final), doc.Sha);
    }

    private static async Task<(ProjectHandoverSnapshot? Scope, string? Error)> ScopeAsync(ApplicationDbContext db, Project project,
        ProjectWorkspace workspace, ProjectGoLive? input, CancellationToken ct)
    {
        if (workspace.ProjectId != project.Id) return (null, "La revisión no pertenece a este proyecto.");
        var order = input?.OrderId is Guid orderId ? await db.ServiceOrders.AsNoTracking()
            .Where(x => x.Id == orderId && x.ProjectId == project.Id && x.ClientId == project.ClientId)
            .Select(x => new { x.Id, x.Title, Signed = x.Status == ServiceOrderStatus.Finalized
                && x.Signatures.Any(s => s.Role == SignatureRole.Client && s.StoragePath != "")
                && x.Signatures.Any(s => s.Role == SignatureRole.Technician && s.StoragePath != "") }).FirstOrDefaultAsync(ct) : null;
        var goLive = input == null ? null : new ProjectGoLive { OrderId = input.OrderId, ExternalOrderEvidence = !input.OrderId.HasValue ? input.ExternalOrderEvidence?.Trim() : null,
            Evidence = input.Evidence?.Trim(), OrderSent = input.OrderSent, WelcomeSent = input.WelcomeSent,
            BillingReady = input.BillingReady, InventoryReady = input.InventoryReady, SupportReady = input.SupportReady };
        if (goLive != null && !goLive.CanComplete(order?.Signed == true))
            return (null, "Guarda el checklist de Go Live completo con una orden firmada o evidencia externa y las referencias de entrega.");
        if (goLive == null && (string.IsNullOrWhiteSpace(project.Objective) || string.IsNullOrWhiteSpace(project.Scope) || string.IsNullOrWhiteSpace(workspace.Charter)))
            return (null, "Guarda el objetivo, el alcance y la definición del acta de inicio antes de emitir.");
        var stakeholders = workspace.GetStakeholders().Select(x => x with
            {
                Name = x.Name?.Trim() ?? "", Role = x.Role?.Trim() ?? "", Email = x.Email?.Trim().ToLowerInvariant() ?? ""
            })
            .OrderBy(x => x.Id).ToList();
        if (stakeholders.Count == 0) return (null, "Agrega al menos un interesado antes de emitir el acta.");
        if (stakeholders.Count >= MaximumSigners) return (null, $"El acta admite hasta {MaximumSigners - 1} interesados y un representante HN.");
        if (stakeholders.Any(x => !ProjectStakeholder.IsValidEmail(x.Email) || x.Name.Length is < 2 or > 180 || x.Role.Length is < 1 or > 120))
            return (null, "Completa el nombre, rol y correo válido de cada interesado del proyecto.");
        if (stakeholders.Select(x => x.Email).Distinct(StringComparer.OrdinalIgnoreCase).Count() != stakeholders.Count)
            return (null, "Cada interesado debe tener un correo distinto para recibir su propia liga de firma.");
        var client = await db.Clients.AsNoTracking().Where(x => x.Id == project.ClientId)
            .Select(x => new { x.Name, x.ClientCode }).SingleOrDefaultAsync(ct);
        if (client == null) return (null, "No se encontró al cliente del proyecto.");
        var owner = await db.EmployeeProfiles.AsNoTracking().Where(x => x.UserId == project.AssignedUserId).Select(x => x.FullName).SingleOrDefaultAsync(ct);
        var reference = goLive == null ? null : order != null
            ? $"Orden finalizada y firmada: {order.Title} · {order.Id:N}" : $"Evidencia de orden externa: {goLive.ExternalOrderEvidence}";
        return (new(project.Id, project.Title, client.Name, client.ClientCode, owner ?? "Sin responsable visible", project.Objective, project.Scope, goLive == null ? workspace.Charter : null,
            workspace.SuccessCriteria, DateOnly.FromDateTime(project.StartDate), DateOnly.FromDateTime(project.EstimatedEndDate), reference, goLive, stakeholders,
            workspace.GetMilestones().OrderBy(x => x.Start).ThenBy(x => x.Id).ToList()), null);
    }

    private async Task<ProjectHandoverSigner> ActiveProviderAsync(string? actorId, CancellationToken ct)
    {
        var account = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == actorId, ct);
        var employee = await db.EmployeeProfiles.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == actorId && x.IsActive, ct);
        var address = account?.Email?.Trim();
        if (employee == null || !ProjectStakeholder.IsValidEmail(address))
            throw new InvalidOperationException("La cuenta que emite debe tener perfil activo y correo válido para representar a HN Solutions.");
        var name = string.IsNullOrWhiteSpace(employee.FullName) ? account!.UserName ?? address : employee.FullName;
        return new() { Name = LevantamientoSurveyService.Clip(name, 180), Email = address!.ToLowerInvariant(), Role = "Responsable de la emisión", RepresentsProvider = true };
    }

    private async Task<ProjectHandover> LockAsync(Guid id, CancellationToken ct)
    {
        var source = db.Database.IsNpgsql()
            ? db.Set<ProjectHandover>().FromSqlInterpolated($"SELECT * FROM \"ProjectHandovers\" WHERE \"Id\" = {id} FOR UPDATE")
            : db.Set<ProjectHandover>().Where(x => x.Id == id);
        var row = await source.SingleOrDefaultAsync(ct) ?? throw new InvalidOperationException("No se encontró el acta.");
        if (db.Entry(row).State == EntityState.Unchanged) await db.Entry(row).ReloadAsync(ct);
        return row;
    }

    private async Task<ProjectHandoverSigner> ReadSignerAsync(Guid actaId, Guid signerId, CancellationToken ct)
    {
        var signer = await db.Set<ProjectHandoverSigner>().SingleOrDefaultAsync(x => x.HandoverId == actaId && x.Id == signerId, ct)
            ?? throw new InvalidOperationException("No se encontró el firmante de esta revisión.");
        if (db.Entry(signer).State == EntityState.Unchanged) await db.Entry(signer).ReloadAsync(ct);
        return signer;
    }

    private void Audit(Guid projectId, string actor, string action, DateTime time) => db.Set<ProjectWorkspaceEvent>().Add(new()
    {
        Id = Guid.NewGuid(), ProjectId = projectId, Actor = LevantamientoSurveyService.Clip(actor, 256), Action = LevantamientoSurveyService.Clip(action, 240), CreatedAt = time
    });

    private static string Subject(string title) => string.Join(" ", title.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
    private static ProjectHandoverSnapshot Snapshot(ProjectHandover record) => JsonSerializer.Deserialize<ProjectHandoverSnapshot>(record.SnapshotJson)!;
    private static bool CheckPdf(byte[] pdf, string sha) => pdf.AsSpan().StartsWith("%PDF-"u8) && Hash(pdf) == sha;
    private static string FileName(string kind, int number, bool final) =>
        $"Acta-{(kind == Charter ? "inicio" : "Go-Live")}-r{number:00}{(final ? "-firmada" : "")}.pdf";
    private static bool SameName(string left, string right) =>
        string.Equals(string.Join(" ", left.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)),
            string.Join(" ", right.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), StringComparison.OrdinalIgnoreCase);
    private static bool IsToken(string? token) => token is { Length: 64 } && token.All(Uri.IsHexDigit);
    private static string TokenHash(string token) => Hash(Encoding.ASCII.GetBytes(token));
    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    private static byte[] ParseSignature(string? dataUrl)
    {
        var bytes = SignatureDataUrl.ParsePng(dataUrl);
        if (bytes == null || bytes.Length > 1024 * 1024 || !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8))
            throw new InvalidOperationException("Dibuja una firma válida antes de continuar.");
        var width = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
        var height = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
        if (width <= 0 || height <= 0 || (long)width * height > 16_000_000)
            throw new InvalidOperationException("La imagen de la firma no tiene un tamaño admitido.");
        using var decoded = Image.Load<Rgba32>(bytes, new PngDecoder { IgnoreMetadata = true });
        var ink = 0;
        for (var row = 0; row < decoded.Height; row++)
            foreach (var pixel in decoded.GetPixelRowSpan(row))
                if (pixel.A > 50 && pixel.R + pixel.G + pixel.B < 630) ink++;
        if (ink < 8 || ink > (long)width * height * .98)
            throw new InvalidOperationException("Dibuja tu firma en el recuadro antes de continuar.");
        using var clean = new MemoryStream();
        decoded.SaveAsPng(clean, new PngEncoder { IgnoreMetadata = true });
        return clean.ToArray();
    }
}
