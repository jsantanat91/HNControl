using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace HNControl.Web.Services;

internal sealed class PayrollReceiptReport(PayrollReceiptData data, string company, string footer, byte[]? logo)
{
    private const string Navy = "#173B5D";
    private const string Blue = "#086DB4";
    private const string Ink = "#203247";
    private const string Muted = "#50647A";
    private const string Pale = "#F2F6FA";
    private const string Rule = "#D5E2ED";
    private static readonly CultureInfo Mexico = CultureInfo.GetCultureInfo("es-MX");

    public byte[] Render()
    {
        var emittedAt = DateTime.UtcNow;
        var seal = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(data)));
        var title = data.IsPaymentRecorded ? "Importe pagado" : "Neto estimado";
        return Document.Create(doc => doc.Page(page =>
        {
            page.Size(PageSizes.Letter);
            page.MarginHorizontal(34);
            page.MarginVertical(25);
            page.DefaultTextStyle(t => t.FontSize(10).FontColor(Ink));
            page.Header().BorderBottom(1).BorderColor(Rule).PaddingBottom(8).Row(row =>
            {
                if (logo is { Length: > 0 })
                    row.RelativeItem().AlignMiddle().Width(120).Height(40).Image(logo).FitArea();
                else
                    row.RelativeItem().AlignMiddle().Text(company).FontSize(17).Bold().FontColor(Navy);
                row.RelativeItem().AlignMiddle().Column(label =>
                {
                    label.Item().AlignRight().Text("Recibo de nómina").FontSize(20).Bold().FontColor(Navy);
                    label.Item().AlignRight().Text("Pago quincenal").FontSize(10).SemiBold().FontColor(Blue);
                });
            });

            page.Content().PaddingVertical(10).Column(col =>
            {
                col.Spacing(12);
                col.Item().Background(Navy).PaddingVertical(10).PaddingHorizontal(13).Row(row =>
                {
                    row.RelativeItem().Column(period =>
                    {
                        period.Item().Text("Periodo de nómina").FontSize(9).FontColor("#E1EFFA");
                        period.Item().Text($"{data.PeriodStart:dd/MM/yyyy} - {data.PeriodEnd:dd/MM/yyyy}")
                            .FontSize(13).SemiBold().FontColor(Colors.White);
                        if (data.IsPaymentRecorded)
                            period.Item().PaddingTop(2).Text($"Fecha de pago {data.PayrollDate:dd/MM/yyyy}").FontSize(9).FontColor("#E1EFFA");
                        else
                            period.Item().PaddingTop(2).Text("Pago pendiente de confirmación").FontSize(9).FontColor("#E1EFFA");
                    });
                    row.RelativeItem().Column(total =>
                    {
                        total.Item().AlignRight().Text($"{title} (MXN)").FontSize(9).FontColor("#E1EFFA");
                        total.Item().AlignRight().Text(Money(data.NetEstimated)).FontSize(20).Bold().FontColor(Colors.White);
                    });
                });

                col.Item().Row(row =>
                {
                    row.Spacing(16);
                    row.RelativeItem().Column(employee =>
                    {
                        Heading(employee, "Empleado");
                        employee.Item().Text(data.FullName).SemiBold();
                        Field(employee, "Puesto", data.Position);
                        Field(employee, "Número de empleado", data.EmployeeNumber);
                    });
                    row.RelativeItem().Column(payroll =>
                    {
                        Heading(payroll, "Datos de nómina");
                        Field(payroll, "NSS", data.Nss);
                        Field(payroll, "Sueldo base mensual", Money(data.SalaryBaseMonthly));
                        Field(payroll, "Base de esta quincena", Money(data.BaseQuincenal));
                    });
                });

                col.Item().EnsureSpace(100).Column(pay =>
                {
                    Heading(pay, "Desglose del pago");
                    pay.Item().Table(table =>
                    {
                        table.ColumnsDefinition(columns =>
                        {
                            columns.RelativeColumn();
                            columns.ConstantColumn(120);
                        });
                        table.Header(h =>
                        {
                            TableHeader(h.Cell()).Text("Concepto");
                            TableHeader(h.Cell()).AlignRight().Text("Importe (MXN)");
                        });
                        Row(table, "Sueldo fijo (80% de la base)", data.Fixed80);
                        Row(table, $"Parte variable ({(data.VariablePercent * 100m).ToString("0.#", Mexico)}% obtenido)", data.VariableAmount);
                        Row(table, "Sueldo de la quincena", data.GrossEstimated, highlight: true);
                        foreach (var item in data.AppliedAdjustments)
                        {
                            var addition = string.Equals(item.Kind, "Bono", StringComparison.OrdinalIgnoreCase);
                            Row(table, item.Concept, addition ? item.Amount : -item.Amount, adjustment: true);
                        }
                        var calculatedNet = data.GrossEstimated - data.Deductions + data.Bonuses;
                        if (calculatedNet < 0)
                            Row(table, "Ajuste al mínimo de pago", -calculatedNet, adjustment: true);
                        Row(table, title, data.NetEstimated, highlight: true);
                    });
                });

                if (data.ImssLines.Count > 0)
                    col.Item().EnsureSpace(110).Column(Imss);

                col.Item().ExtendVertical().AlignBottom().ShowEntire().Background(Pale).BorderLeft(3).BorderColor(Blue).Padding(9).Column(signature =>
                {
                    Heading(signature, "Sello digital de HN Control");
                    signature.Item().Text($"Emisión {AppTime.ToMx(emittedAt):dd/MM/yyyy HH:mm:ss} · Hora de Ciudad de México").FontSize(9);
                    signature.Item().PaddingTop(3).Text($"Huella del recibo · SHA-256   {seal}").FontSize(7.5f).FontColor(Muted);
                });
            });

            page.Footer().BorderTop(1).BorderColor(Rule).PaddingTop(5).Row(row =>
            {
                row.RelativeItem().Text($"{footer} · Nómina").FontSize(8).SemiBold().FontColor(Navy);
                row.RelativeItem().AlignRight().Text(text =>
                {
                    text.DefaultTextStyle(s => s.FontSize(8).FontColor(Muted));
                    text.Span("Página "); text.CurrentPageNumber(); text.Span(" de "); text.TotalPages();
                });
            });
        })).WithMetadata(new DocumentMetadata { Title = "Recibo de nómina", Author = company }).GeneratePdf();
    }

    private void Imss(ColumnDescriptor col)
    {
        Heading(col, "Aportaciones IMSS · referencia");
        col.Item().PaddingBottom(5).Text("Cuotas informativas estimadas. El neto se calcula con el desglose del pago.").FontSize(9).FontColor(Muted);
        col.Item().Table(table =>
        {
            table.ColumnsDefinition(columns =>
            {
                columns.RelativeColumn();
                columns.ConstantColumn(62);
                columns.ConstantColumn(85);
                columns.ConstantColumn(66);
                columns.ConstantColumn(85);
            });
            table.Header(h =>
            {
                TableHeader(h.Cell()).Text("Concepto");
                foreach (var label in new[] { "% Patrón", "Patrón", "% Empleado", "Empleado" })
                    TableHeader(h.Cell()).AlignRight().Text(label);
            });
            foreach (var item in data.ImssLines)
            {
                TableCell(table.Cell()).Text(item.Concept);
                TableCell(table.Cell()).AlignRight().Text(item.EmployerRate.ToString("0.###", Mexico) + "%");
                TableCell(table.Cell()).AlignRight().Text(Money(item.EmployerPeriodAmount));
                TableCell(table.Cell()).AlignRight().Text(item.EmployeeRate.ToString("0.###", Mexico) + "%");
                TableCell(table.Cell()).AlignRight().Text(Money(item.EmployeePeriodAmount));
            }
            TableCell(table.Cell().ColumnSpan(2), true).Text("Total");
            TableCell(table.Cell(), true).AlignRight().Text(Money(data.ImssEmployerPeriodTotal));
            TableCell(table.Cell(), true).Text("");
            TableCell(table.Cell(), true).AlignRight().Text(Money(data.ImssEmployeePeriodTotal));
        });
    }

    private static void Heading(ColumnDescriptor col, string title) =>
        col.Item().PaddingBottom(4).Text(title).FontSize(11.5f).Bold().FontColor(Navy);

    private static void Field(ColumnDescriptor col, string label, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        col.Item().PaddingTop(2).Text(text =>
        {
            text.Span(label + " ").SemiBold().FontColor(Muted);
            text.Span(value);
        });
    }

    private static void Row(TableDescriptor table, string label, decimal amount, bool highlight = false, bool adjustment = false)
    {
        var sign = adjustment && amount > 0 ? "+" : "";
        var color = adjustment ? (amount < 0 ? "#923936" : "#21604B") : highlight ? Navy : Ink;
        TableCell(table.Cell(), highlight).Text(label).FontColor(color);
        TableCell(table.Cell(), highlight).AlignRight().Text(sign + Money(amount)).SemiBold().FontColor(color);
    }

    private static IContainer TableHeader(IContainer cell) => cell.Background(Navy).Padding(5)
        .DefaultTextStyle(t => t.FontSize(9).SemiBold().FontColor(Colors.White));

    private static IContainer TableCell(IContainer cell, bool highlight = false)
    {
        if (highlight) cell = cell.Background(Pale).DefaultTextStyle(t => t.SemiBold());
        return cell.BorderBottom(0.5f).BorderColor(Rule).Padding(5);
    }

    private static string Money(decimal amount) => amount.ToString("C2", Mexico);
}
