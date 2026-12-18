using System.Text.RegularExpressions;

namespace HNControl.Web.Services;

public static partial class WhatsAppRecipient
{
    [GeneratedRegex(@"\A[A-Z]{2}\.(?:ENT\.)?[a-zA-Z0-9]{1,128}\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    public static bool IsId(string value) => IdPattern().IsMatch(value);

    // Los números recibidos de Meta ya llevan país. Solo aplicar la convención mexicana a captura local.
    public static string Phone(string? input, bool local = true)
    {
        var value = input?.Trim() ?? "";
        if (value.Length is 0 or > 50 || value.StartsWith('@')) return "";
        if (value.StartsWith('+')) { value = value[1..]; local = false; }
        if (value.Any(c => !char.IsAsciiDigit(c) && c is not (' ' or '-' or '(' or ')' or '.'))) return "";
        var digits = new string(value.Where(char.IsAsciiDigit).ToArray());
        if (digits.StartsWith("00", StringComparison.Ordinal)) { digits = digits[2..]; local = false; }
        if (local && digits.Length == 10) digits = "52" + digits;
        if (digits.Length == 13 && digits.StartsWith("521", StringComparison.Ordinal)) digits = "52" + digits[3..];
        return digits.Length is >= 8 and <= 15 && digits[0] != '0' ? digits : "";
    }

    // Mantener el prefijo internacional al volver a validar en el emisor de plantillas.
    public static string PhoneOnly(string? input)
    {
        var digits = Phone(input);
        return digits.Length > 0 ? "+" + digits : throw new InvalidOperationException("Este aviso requiere un teléfono válido.");
    }

    public static string Parse(string? value)
    {
        var raw = value?.Trim() ?? "";
        if (IsId(raw)) return raw;
        var phone = Phone(raw);
        if (phone.Length > 0) return phone;
        throw new InvalidOperationException("Usa un teléfono o ID de WhatsApp válido. Busca el @usuario en la bandeja para responderle.");
    }

    public static List<string> Alerts(string? csv)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in (csv ?? "").Split([',', ';', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            // Conservar listas históricas separadas por espacios sin partir un teléfono formateado.
            var parts = item.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 1 && parts.All(p => IsId(p) || Phone(p).Length > 0))
                foreach (var part in parts) result.Add(Parse(part));
            else result.Add(Parse(item));
        }
        return result.ToList();
    }
}
