using HNControl.Web.Models;
using PdfSharpCore.Pdf;
using PdfSharpCore.Pdf.IO;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace HNControl.Web.Services;

internal sealed record ProjectHandoverSnapshot(
    Guid ProjectId, string Title, string Client, string ClientCode, string Owner,
    string Objective, string Scope, string? Charter, string Criteria, DateOnly Start, DateOnly End,
    string? OrderReference, ProjectGoLive? GoLive, IReadOnlyList<ProjectStakeholder> Stakeholders,
    IReadOnlyList<ProjectMilestone> Milestones);

internal static class ProjectHandoverPdf
{
    internal const string Navy = "#112742";
    internal const string Teal = "#13675C";
    private static readonly Lazy<byte[]?> Logo = new(ReadLogo);

    public static byte[] Render(ProjectHandoverSnapshot snapshot, ProjectHandover record, IReadOnlyList<ProjectHandoverSigner> signers)
        => Document.Create(document => document.Page(page =>
        {
            var title = ProjectHandoverService.Title(record.Kind);
            PageStyle(page, $"{title} · revisión {record.Number:00}");
            page.Content().PaddingTop(18).Column(content =>
            {
                content.Spacing(13);
                content.Item().Background(Navy).Padding(18).Column(heading =>
                {
                    heading.Spacing(5);
                    heading.Item().Text(record.Kind == ProjectHandoverService.Charter ? "ACTA DE INICIO" : "ACTA DE ENTREGA · GO LIVE").FontColor("#A9E8DC").FontSize(11).SemiBold();
                    heading.Item().Text(snapshot.Title).FontColor(Colors.White).FontSize(21).SemiBold();
                    heading.Item().Text($"{snapshot.Client} · {snapshot.ClientCode}").FontColor("#E2EDF8");
                });
                content.Item().Element(box => Details(box, "Expediente",
                    $"Identificador: {record.Id:N}\nResponsable: {snapshot.Owner}\nPlaneación: {snapshot.Start:dd/MM/yyyy} al {snapshot.End:dd/MM/yyyy}\nEmisión: {AppTime.ToMx(record.IssuedAt):dd/MM/yyyy HH:mm} (Ciudad de México)"));
                if (!string.IsNullOrWhiteSpace(snapshot.Objective)) content.Item().Element(box => Details(box, "Objetivo", snapshot.Objective));
                if (!string.IsNullOrWhiteSpace(snapshot.Scope)) content.Item().Element(box => Details(box, snapshot.GoLive == null ? "Alcance del proyecto" : "Alcance entregado", snapshot.Scope));
                if (!string.IsNullOrWhiteSpace(snapshot.Charter)) content.Item().Element(box => Details(box, "Definición del proyecto", snapshot.Charter));
                if (!string.IsNullOrWhiteSpace(snapshot.Criteria)) content.Item().Element(box => Details(box, "Criterios de aceptación", snapshot.Criteria));
                if (snapshot.GoLive is { } goLive)
                {
                    content.Item().Element(box => Details(box, "Constancia de entrega", $"{snapshot.OrderReference}\n{goLive.Evidence}"));
                    content.Item().Element(box => Details(box, "Puesta en marcha", "Orden de servicio y bienvenida enviadas. Facturación, inventario y soporte verificados."));
                }
                if (snapshot.Milestones.Count > 0)
                    content.Item().Element(box => Details(box, "Hitos registrados", string.Join("\n", snapshot.Milestones.Select(m =>
                        $"{m.Title} · {m.Start:dd/MM/yyyy}–{m.End:dd/MM/yyyy} · {(m.Done ? "Completado" : "Pendiente")}"))));
                content.Item().Element(box => Details(box, "Firmantes", string.Join("\n", signers.Select(s =>
                    $"{s.Name} · {s.Role}{(s.RepresentsProvider ? " · Representación de HN Solutions" : "")}"))));
                content.Item().Text("Las firmas electrónicas se incorporan en la hoja de evidencias de esta revisión.").FontColor(Teal).SemiBold();
            });
        })).GeneratePdf();

    public static byte[] AppendSignatures(ProjectHandover record, IReadOnlyList<ProjectHandoverSigner> signers)
    {
        var appendix = Document.Create(document => document.Page(page =>
        {
            PageStyle(page, $"Evidencia de firma · revisión {record.Number:00}", "HN Control · Anexo de firmas");
            page.Content().PaddingTop(18).Column(content =>
            {
                content.Spacing(9);
                content.Item().Text("Registro de firmas autógrafas").FontSize(22).SemiBold();
                content.Item().Text($"Acta {record.Id:N}");
                content.Item().Text("Huella SHA-256 del documento original").FontColor(Teal).SemiBold();
                content.Item().Text(record.OriginalPdfSha256).FontSize(9);
                content.Item().Element(box => Details(box, "Consentimiento aceptado",
                    record.Kind == ProjectHandoverService.Charter ? ProjectHandoverService.CharterConsent : ProjectHandoverService.SignatureConsent));
                foreach (var signer in signers)
                {
                    content.Item().ShowEntire().Border(1).BorderColor("#DBE5EF").Padding(10).Column(box =>
                    {
                        box.Spacing(3);
                        box.Item().Text(signer.Name).FontSize(13).SemiBold();
                        box.Item().Text($"{signer.Role}{(signer.RepresentsProvider ? " · Representación de HN Solutions" : "")}");
                        box.Item().Text(signer.Email).FontSize(9);
                        box.Item().Text($"{AppTime.ToMx(signer.SignedAt!.Value):dd/MM/yyyy HH:mm:ss} · Hora de Ciudad de México");
                        box.Item().Height(56).Image(signer.SignaturePng!).FitArea();
                        box.Item().Text($"Huella SHA-256 de la firma: {signer.SignatureSha256}").FontSize(8);
                    });
                }
            });
        })).GeneratePdf();
        using var merged = new PdfDocument();
        using var original = PdfReader.Open(new MemoryStream(record.OriginalPdf), PdfDocumentOpenMode.Import);
        using var signatures = PdfReader.Open(new MemoryStream(appendix), PdfDocumentOpenMode.Import);
        foreach (var item in original.Pages) merged.AddPage(item);
        foreach (var item in signatures.Pages) merged.AddPage(item);
        using var stream = new MemoryStream();
        merged.Save(stream, false);
        return stream.ToArray();
    }

    internal static void PageStyle(PageDescriptor page, string label, string footer = "HN Control")
    {
        page.Size(PageSizes.Letter);
        page.Margin(44);
        page.DefaultTextStyle(style => style.FontSize(10).FontColor(Navy));
        page.Header().BorderBottom(2).BorderColor(Teal).PaddingBottom(8).Row(row =>
        {
            if (Logo.Value is { } logo) row.ConstantItem(110).Height(28).AlignLeft().Image(logo).FitArea();
            else row.RelativeItem().AlignMiddle().Text("HN Solutions").SemiBold().FontSize(13);
            row.RelativeItem().AlignMiddle().AlignRight().Text(label).FontColor(Teal).FontSize(9);
        });
        page.Footer().PaddingTop(10).AlignRight().Text(text =>
        {
            text.DefaultTextStyle(s => s.FontSize(8));
            text.Span(footer + "  ·  ");
            text.CurrentPageNumber();
            text.Span(" / ");
            text.TotalPages();
        });
    }

    internal static void Details(IContainer container, string title, string content) => container.Column(box =>
    {
        box.Spacing(4);
        box.Item().Text(title).FontSize(12).FontColor(Teal).SemiBold();
        box.Item().Text(content);
    });

    private static byte[]? ReadLogo()
    {
        try { return File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "assets", "logo.png")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
