using System.Globalization;

namespace HNControl.Web.Services;

public static class PayrollReceiptEmail
{
    public static (string Subject, string Body, string FileName) Build(PayrollReceiptData data)
    {
        var period = $"{data.PeriodStart:dd/MM/yyyy} al {data.PeriodEnd:dd/MM/yyyy}";
        var title = data.IsPaymentRecorded ? "Pago de nómina confirmado" : "Tu recibo de nómina está disponible";
        var amountLabel = data.IsPaymentRecorded ? "Importe pagado" : "Neto estimado";
        var amount = data.NetEstimated.ToString("C2", CultureInfo.GetCultureInfo("es-MX"));
        var paymentDate = data.IsPaymentRecorded
            ? $"<br><strong>Fecha de pago</strong> &nbsp; {data.PayrollDate:dd/MM/yyyy}" : "";
        var content = $"""
            <p>Hola, <strong>{ClientCommunicationTemplates.E(data.FullName)}</strong>.</p>
            <p>{(data.IsPaymentRecorded ? "Registramos tu pago de nómina de esta quincena." : "Ya puedes consultar el detalle de esta quincena.")}</p>
            <table role="presentation" style="width:100%;background:#f2f6fa;border:1px solid #d5e2ed;border-collapse:collapse">
            <tr><td style="padding:16px 18px;border-left:3px solid #086db4">
            <div style="font-size:13px;color:#50647a">{amountLabel} · MXN</div>
            <strong style="font-size:25px;color:#173b5d">{amount}</strong>
            <div style="margin-top:8px"><strong>Periodo</strong> &nbsp; {period}{paymentDate}</div>
            </td></tr></table>
            <p style="margin-top:18px">Abre el recibo PDF adjunto para revisar el sueldo de la quincena y cada concepto aplicado.</p>
            """;
        return ($"{title} · {period}", ClientCommunicationTemplates.Layout(title, content, "Administración y Nómina"),
            $"recibo_nomina_{data.PeriodStart:yyyyMMdd}_{data.PeriodEnd:yyyyMMdd}.pdf");
    }
}
