using System.ComponentModel.DataAnnotations;
using System.Globalization;
using HNControl.Web.Models;

namespace HNControl.Web.Services;

public sealed class WebServiceContractData
{
    [MaxLength(100)] public string? PlatformName { get; set; }
    [MaxLength(200), WebServiceUrl] public string? ServiceUrl { get; set; }
    [MaxLength(80)] public string? PlanName { get; set; }
    [MaxLength(600)] public string? IncludedScope { get; set; }
    [Range(1, 1000000)] public int? LicensedQuantity { get; set; }
    [MaxLength(40)] public string? LicenseUnit { get; set; }
    [MaxLength(120)] public string? SupportHours { get; set; }
    public bool IncludeCheckInAnnex { get; set; }
    [MaxLength(600)] public string? CheckInRecords { get; set; }
    [MaxLength(600)] public string? CheckInSla { get; set; }
    [MaxLength(500)] public string? CheckInExports { get; set; }
    [MaxLength(500)] public string? CheckInExit { get; set; }
    [MaxLength(600)] public string? CheckInProcessing { get; set; }
    [MaxLength(350)] public string? CheckInCapacity { get; set; }
}

public sealed class WebServiceUrlAttribute : ValidationAttribute
{
    public WebServiceUrlAttribute() => ErrorMessage = "Use una URL HTTPS pública, sin usuario, contraseña, parámetros ni fragmentos.";
    public override bool IsValid(object? value) => value == null || string.IsNullOrWhiteSpace(value.ToString())
        || WebServiceContract.IsValidUrl(value.ToString());
}

public static class WebServiceContract
{
    public const string Variant = "WebMensual";
    public const string StandardVariant = "Servicios";
    public const string CheckInUrl = "https://checkin.hubnet-solutions.net/";
    public const string GpsUrl = "https://gps.hubnet-solutions.com.mx/";
    private const string VariantKey = "VarianteContrato";
    private const string CheckInAnnexKey = "WebAnexoCheckin";
    private static readonly (string Key, string Property)[] Fields =
    [
        ("WebPlataforma", nameof(WebServiceContractData.PlatformName)), ("WebUrl", nameof(WebServiceContractData.ServiceUrl)),
        ("WebPlan", nameof(WebServiceContractData.PlanName)), ("WebAlcance", nameof(WebServiceContractData.IncludedScope)),
        ("WebCantidad", nameof(WebServiceContractData.LicensedQuantity)), ("WebUnidad", nameof(WebServiceContractData.LicenseUnit)),
        ("WebHorario", nameof(WebServiceContractData.SupportHours)),
        ("CheckinRegistros", nameof(WebServiceContractData.CheckInRecords)),
        ("CheckinSla", nameof(WebServiceContractData.CheckInSla)),
        ("CheckinExportacion", nameof(WebServiceContractData.CheckInExports)),
        ("CheckinSalida", nameof(WebServiceContractData.CheckInExit)),
        ("CheckinTratamiento", nameof(WebServiceContractData.CheckInProcessing)),
        ("CheckinCapacidad", nameof(WebServiceContractData.CheckInCapacity))
    ];

    public static bool IsWeb(ClientServiceContract? contract) => ClientServiceContractMetadata.ParseMeta(contract?.Notes)
        .TryGetValue(VariantKey, out var variant) && string.Equals(variant, Variant, StringComparison.OrdinalIgnoreCase);

    public static bool IsValidUrl(string? value) => !string.IsNullOrWhiteSpace(value)
        && Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && !string.IsNullOrWhiteSpace(uri.Host) && string.IsNullOrEmpty(uri.UserInfo)
        && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment);

    private static bool IsCheckIn(string? url) => IsValidUrl(url)
        && new Uri(url!.Trim()).Host.Equals(new Uri(CheckInUrl).Host, StringComparison.OrdinalIgnoreCase);

    public static int TemplateRevision(ClientServiceContract? contract)
    {
        if (!IsWeb(contract)) return 0;
        var data = Read(contract!.Notes);
        return data.IncludeCheckInAnnex && IsCheckIn(data.ServiceUrl)
            ? ClientSigningSnapshot.CheckInWebTemplateRevision : ClientSigningSnapshot.CurrentWebTemplateRevision;
    }

    public static WebServiceContractData DraftCheckInAnnex() => new()
    {
        CheckInRecords = "Check-in registra fecha, hora, origen y folio de las marcas. Las omisiones se tramitan mediante ajustes trazables. Con el módulo de firmas habilitado, se conservan los PDFs firmados con verificación SHA-256. El empleador valida la jornada, complementa los datos requeridos para exhibirla y facilita su consulta. Cuando apliquen las disposiciones de la STPS, la persona trabajadora podrá pedir aclaración dentro de los 15 días siguientes al registro.",
        CheckInSla = "Primera respuesta humana dentro de 4 horas hábiles de soporte ante una caída total y de 1 día hábil de soporte para los demás incidentes, desde la recepción del ticket. [POR CONFIRMAR: disponibilidad mensual, medición, exclusiones, cobertura crítica fuera de horario y créditos pactados.]",
        CheckInExports = "HN entregará por un canal seguro los reportes en CSV y PDF y los metadatos disponibles en un máximo de 10 días hábiles desde la recepción de la solicitud del contacto autorizado. Si existe un requerimiento de autoridad, HN colaborará para atender el plazo aplicable. La exportación podrá solicitarse durante el año de custodia previsto tras la baja del servicio, salvo que corresponda un plazo mayor.",
        CheckInExit = "Para terminar por decisión comercial de HN, se avisará por escrito con al menos 60 días naturales de anticipación. HN mantendrá el acceso para exportar durante el preaviso y coordinará la entrega de datos antes del cierre. Cuando el cliente solicite la cancelación, regirá el efecto inmediato previsto en el contrato.",
        CheckInProcessing = "HN dará aviso inicial al cliente sin demora y como máximo dentro de 24 horas de conocer una vulneración que afecte sus datos. Cuando corresponda, el responsable avisará de inmediato a las personas titulares. Los subencargados requieren autorización expresa previa. [POR CONFIRMAR: país de alojamiento y respaldos, subencargados autorizados y transferencias o remisiones aplicables.]",
        CheckInCapacity = "HN comunicará el límite y cotizará la ampliación antes de aplicarla. Todo cargo requiere aceptación escrita del cliente. Si el límite impide registrar una marca, el cliente usará el registro alternativo acordado y documentará la fecha y hora originales. Las incidencias se conciliarán mediante el flujo de ajustes."
    };

    public static WebServiceContractData Read(string? notes)
    {
        var meta = ClientServiceContractMetadata.ParseMeta(notes);
        var data = new WebServiceContractData
        {
            IncludeCheckInAnnex = meta.TryGetValue(CheckInAnnexKey, out var annex)
                && bool.TryParse(annex, out var include) && include
        };
        foreach (var field in Fields)
        {
            if (!meta.TryGetValue(field.Key, out var value)) continue;
            var property = typeof(WebServiceContractData).GetProperty(field.Property)!;
            if (property.PropertyType == typeof(int?))
            {
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var quantity))
                    property.SetValue(data, quantity);
            }
            else property.SetValue(data, value);
        }
        return data;
    }

    public static string Write(string? notes, WebServiceContractData? data, bool enabled)
    {
        var replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { VariantKey };
        if (enabled)
        {
            replaced.UnionWith(Fields.Select(x => x.Key));
            replaced.UnionWith(["Recurrencia", "TiposServicio", "Plazo", CheckInAnnexKey]);
        }
        var lines = (notes ?? "").Split('\n').Select(x => x.TrimEnd('\r'))
            .Where(x => !replaced.Contains(MetaKey(x))).ToList();
        if (enabled)
        {
            lines.Add($"[META] {VariantKey}={Variant}");
            lines.Add("[META] Recurrencia=Mensual");
            lines.Add("[META] TiposServicio=Otro");
            lines.Add("[META] Plazo=Indefinido");
            data ??= new();
            if (data.IncludeCheckInAnnex) lines.Add($"[META] {CheckInAnnexKey}=true");
            foreach (var field in Fields)
            {
                var raw = typeof(WebServiceContractData).GetProperty(field.Property)!.GetValue(data);
                var value = raw is int quantity ? quantity.ToString(CultureInfo.InvariantCulture) : raw as string ?? "";
                value = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
                if (value.Length > 0) lines.Add($"[META] {field.Key}={value}");
            }
        }
        return string.Join(Environment.NewLine, lines).Trim();
    }

    // Shared commercial fields remain editable. Hidden technical fields retain their stored values.
    public static string PreserveHiddenServiceMetadata(string? original, string rebuilt)
    {
        var shared = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Recurrencia", "TiposServicio", "Plazo", "CostoInstalacion", "COSTOINST", "VentaId" };
        var preserved = ClientServiceContractMetadata.ParseMeta(original).Where(x => !shared.Contains(x.Key))
            .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
        var lines = rebuilt.Split('\n').Select(x => x.TrimEnd('\r')).Where(x => !preserved.ContainsKey(MetaKey(x)));
        return string.Join(Environment.NewLine, lines.Concat(preserved.Select(x => $"[META] {x.Key}={x.Value}"))).Trim();
    }

    public static IReadOnlyList<string> MissingRequired(ClientServiceContract? contract)
    {
        if (contract == null) return ["servicio web vinculado"];
        if (!IsWeb(contract)) return [];
        var data = Read(contract.Notes);
        var meta = ClientServiceContractMetadata.ParseMeta(contract.Notes);
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(data.PlatformName)) missing.Add("nombre de la plataforma");
        if (!IsValidUrl(data.ServiceUrl)) missing.Add("URL HTTPS pública de la plataforma");
        if (string.IsNullOrWhiteSpace(data.IncludedScope)) missing.Add("alcance incluido del servicio web");
        if (string.IsNullOrWhiteSpace(data.SupportHours)) missing.Add("horario de soporte contratado");
        var hasQuantity = meta.TryGetValue("WebCantidad", out var quantityText) && !string.IsNullOrWhiteSpace(quantityText);
        var hasUnit = !string.IsNullOrWhiteSpace(data.LicenseUnit);
        if (hasQuantity || hasUnit)
        {
            if (data.LicensedQuantity is not (>= 1 and <= 1000000)) missing.Add("cantidad de licencias entre 1 y 1000000");
            if (!hasUnit) missing.Add("unidad de licencia");
        }
        if (contract.MonthlyAmount is not > 0) missing.Add("mensualidad mayor a cero");
        if (!contract.ContractStartDate.HasValue) missing.Add("fecha de inicio del servicio web");
        if (meta.TryGetValue("Recurrencia", out var recurrence) && !string.IsNullOrWhiteSpace(recurrence)
            && !recurrence.Equals("Mensual", StringComparison.OrdinalIgnoreCase)) missing.Add("facturación mensual del servicio web");
        if (meta.TryGetValue("Plazo", out var term) && !string.IsNullOrWhiteSpace(term)
            && !term.Equals("Indefinido", StringComparison.OrdinalIgnoreCase)) missing.Add("servicio web mensual sin plazo forzoso");
        if (contract.ContractEndDate.HasValue) missing.Add("servicio web sin fecha de vencimiento fija");
        if (data.IncludeCheckInAnnex)
        {
            if (!IsCheckIn(data.ServiceUrl)) missing.Add("URL oficial de HN Check-in para el anexo");
            foreach (var (value, label, limit) in new (string?, string, int)[]
            {
                (data.CheckInRecords, "funciones verificadas de registro y evidencia", 600),
                (data.CheckInSla, "SLA, cobertura y créditos acordados", 600),
                (data.CheckInExports, "formato, plazos y custodia de exportación", 500),
                (data.CheckInExit, "preaviso y transición de salida", 500),
                (data.CheckInProcessing, "alojamiento, subencargados y plazo de aviso", 600),
                (data.CheckInCapacity, "reglas para ampliar la capacidad contratada", 350)
            })
            {
                if (string.IsNullOrWhiteSpace(value) || value.Contains("[POR CONFIRMAR", StringComparison.OrdinalIgnoreCase))
                    missing.Add(label);
                else if (value.Length > limit) missing.Add($"{label} (máximo {limit} caracteres)");
            }
        }
        return missing;
    }

    public static Dictionary<string, string> Replacements(ClientServiceContract? contract)
    {
        var data = Read(contract?.Notes);
        string Known(string? value) => string.IsNullOrWhiteSpace(value) ? "No especificado" : value.Trim();
        return new()
        {
            ["WEBPLATAFORMA"] = Known(data.PlatformName), ["WEBURL"] = IsValidUrl(data.ServiceUrl) ? data.ServiceUrl!.Trim() : "No especificada",
            ["WEBPLAN"] = Known(data.PlanName), ["WEBALCANCE"] = Known(data.IncludedScope),
            ["WEBLICENCIAS"] = data.LicensedQuantity is >= 1 and <= 1000000 && !string.IsNullOrWhiteSpace(data.LicenseUnit)
                ? $"{data.LicensedQuantity.Value.ToString(CultureInfo.InvariantCulture)} {data.LicenseUnit.Trim()}" : "No especificadas",
            ["WEBHORARIO"] = Known(data.SupportHours),
            ["CHECKINREGISTROS"] = Pending(data.CheckInRecords),
            ["CHECKINSLA"] = Pending(data.CheckInSla),
            ["CHECKINEXPORTACION"] = Pending(data.CheckInExports),
            ["CHECKINSALIDA"] = Pending(data.CheckInExit),
            ["CHECKINTRATAMIENTO"] = Pending(data.CheckInProcessing),
            ["CHECKINCAPACIDAD"] = Pending(data.CheckInCapacity)
        };
    }

    private static string Pending(string? value) => string.IsNullOrWhiteSpace(value) ? "Pendiente de acordar" : value.Trim();

    private static string MetaKey(string line)
    {
        var value = line.Trim();
        if (!value.StartsWith("[META]", StringComparison.OrdinalIgnoreCase)) return "";
        var parts = value[6..].Trim().Split('=', 2, StringSplitOptions.TrimEntries);
        return parts.Length == 2 ? parts[0] : "";
    }
}
