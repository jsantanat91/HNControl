using HNControl.Web.Models;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace HNControl.Web.Services;

public static class ProjectCharterPdf
{
    public static byte[] Render(Project project, ProjectWorkspace workspace) => Document.Create(document => document.Page(page =>
    {
        var revision = workspace.Revision.ToString("00");
        ProjectHandoverPdf.PageStyle(page, $"Acta de inicio · revisión del expediente {revision}");
        page.Content().PaddingTop(18).Column(body =>
        {
            body.Spacing(13);
            body.Item().Background(ProjectHandoverPdf.Navy).Padding(18).Column(heading =>
            {
                heading.Spacing(5);
                heading.Item().Text("ACTA DE INICIO DEL PROYECTO").FontColor("#A9E8DC").FontSize(11).SemiBold();
                heading.Item().Text(project.Title).FontColor(Colors.White).FontSize(21).SemiBold();
                heading.Item().Text(project.Client?.Name ?? "Proyecto interno").FontColor("#E2EDF8");
            });
            body.Item().Border(1).BorderColor("#DBE5EF").Padding(11).Row(row =>
            {
                row.RelativeItem().Element(box => ProjectHandoverPdf.Details(box, "Responsable", project.AssignedEmployee?.FullName ?? "Por definir"));
                row.RelativeItem().Element(box => ProjectHandoverPdf.Details(box, "Fechas previstas",
                    $"{AppTime.ToMx(project.StartDate):dd/MM/yyyy} al {AppTime.ToMx(project.EstimatedEndDate):dd/MM/yyyy}"));
            });
            AddSection(body, "Objetivo", project.Objective);
            AddSection(body, "Alcance", project.Scope);
            AddSection(body, "Definición y acuerdos iniciales", workspace.Charter);
            AddSection(body, "Criterios de aceptación", workspace.SuccessCriteria);

            var stakeholders = workspace.GetStakeholders().OrderBy(x => x.Name);
            AddSection(body, "Interesados", string.Join('\n', stakeholders.Select(x => $"{x.Name} · {x.Role}")));
            var milestones = workspace.GetMilestones().OrderBy(x => x.Start).ThenBy(x => x.Title);
            AddSection(body, "Hitos", string.Join('\n', milestones.Select(x => $"{x.Start:dd/MM/yyyy} al {x.End:dd/MM/yyyy} · {x.Title}")));
        });
    })).GeneratePdf();

    private static void AddSection(ColumnDescriptor body, string heading, string text)
    {
        if (!string.IsNullOrWhiteSpace(text)) body.Item().Element(box => ProjectHandoverPdf.Details(box, heading, text));
    }
}
