using Microsoft.AspNetCore.Mvc.Rendering;

namespace HNControl.Web.Services;

public static class SatPayrollCatalog
{
    public static IReadOnlyDictionary<string, string> Contracts { get; } = new Dictionary<string, string>
    {
        ["01"] = "Por tiempo indeterminado",
        ["02"] = "Por obra determinada",
        ["03"] = "Por tiempo determinado",
        ["04"] = "Por temporada",
        ["05"] = "Sujeto a prueba",
        ["06"] = "Con capacitación inicial",
        ["07"] = "Pago por hora laborada",
        ["08"] = "Por comisión laboral",
        ["09"] = "Sin relación de trabajo",
        ["10"] = "Jubilación, pensión o retiro",
        ["99"] = "Otro contrato"
    };

    public static IReadOnlyDictionary<string, string> Workdays { get; } = new Dictionary<string, string>
    {
        ["01"] = "Diurna",
        ["02"] = "Nocturna",
        ["03"] = "Mixta",
        ["04"] = "Por hora",
        ["05"] = "Reducida",
        ["06"] = "Continuada",
        ["07"] = "Partida",
        ["08"] = "Por turnos",
        ["99"] = "Otra jornada"
    };

    public static IReadOnlyDictionary<string, string> Risks { get; } = new Dictionary<string, string>
    {
        ["1"] = "Clase I",
        ["2"] = "Clase II",
        ["3"] = "Clase III",
        ["4"] = "Clase IV",
        ["5"] = "Clase V",
        ["99"] = "No aplica"
    };

    public static IEnumerable<SelectListItem> Options(IReadOnlyDictionary<string, string> catalog, string? storedCode)
    {
        if (!string.IsNullOrWhiteSpace(storedCode) && !catalog.ContainsKey(storedCode))
            yield return new SelectListItem($"{storedCode} · Clave anterior", storedCode);

        foreach (var (code, description) in catalog)
            yield return new SelectListItem($"{code} · {description}", code);
    }

    public static string Describe(IReadOnlyDictionary<string, string> catalog, string? code)
        => string.IsNullOrWhiteSpace(code) ? "Sin registrar"
            : catalog.TryGetValue(code, out var description) ? $"{code} · {description}" : code;
}
