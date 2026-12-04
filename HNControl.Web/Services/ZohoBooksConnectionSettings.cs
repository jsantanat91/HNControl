using System.Security.Cryptography;
using HNControl.Web.Data;
using HNControl.Web.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace HNControl.Web.Services;

public sealed class ZohoBooksConnectionSettings(ApplicationDbContext db, IConfiguration configuration, IDataProtectionProvider protection)
{
    private readonly IDataProtector _secretProtection = protection.CreateProtector("HNControl.ZohoBooks.ClientSecret.v1");
    private readonly IDataProtector _refreshProtection = protection.CreateProtector("HNControl.ZohoBooks.RefreshToken.v1");

    internal async Task<ZohoBooksCredentials> ReadAsync(CancellationToken ct)
    {
        try
        {
            var stored = await db.ZohoBooksConnections.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == ZohoBooksConnection.SettingsId, ct);
            return stored is null ? ZohoBooksCredentials.FromEnvironment(configuration) : ReadStored(stored);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return ZohoBooksCredentials.FromEnvironment(configuration);
        }
    }

    public async Task<string?> SaveAsync(string dataCenter, string organizationId, string clientId,
        string? clientSecret, string? refreshToken, Guid revision, CancellationToken ct)
    {
        dataCenter = dataCenter.Trim().ToLowerInvariant();
        organizationId = organizationId.Trim();
        clientId = clientId.Trim();
        if (!ZohoBooksCredentials.IsDataCenter(dataCenter)) return "Selecciona la región de tu organización en Zoho Books.";
        if (!ZohoBooksCredentials.IsNumericId(organizationId)) return "El ID de la organización debe contener solo dígitos.";
        if (clientId.Length is 0 or > 300) return "Captura el Client ID de tu aplicación de Zoho.";

        try
        {
            var stored = await db.ZohoBooksConnections.SingleOrDefaultAsync(x => x.Id == ZohoBooksConnection.SettingsId, ct);
            var current = stored is null ? ZohoBooksCredentials.FromEnvironment(configuration) : ReadStored(stored);
            if (current.Revision != revision) return "Otra sesión cambió la configuración. Recarga la página antes de guardar.";

            var sameOrganization = current.DataCenter == dataCenter && current.OrganizationId == organizationId;
            if (!sameOrganization && await db.SolutionProposals.AnyAsync(ct))
                return "La región y la organización se conservan porque ya hay propuestas ligadas a Zoho Books. Puedes renovar las credenciales de esa organización.";

            var keepCredentials = sameOrganization && current.ClientId == clientId;
            var secret = clientSecret?.Trim();
            var token = refreshToken?.Trim();
            if (keepCredentials)
            {
                if (string.IsNullOrEmpty(secret)) secret = current.ClientSecret;
                if (string.IsNullOrEmpty(token)) token = current.RefreshToken;
            }
            if (string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(token))
                return "Captura el Client Secret y el Refresh Token. Son necesarios en el primer registro y al cambiar de aplicación, región u organización.";
            if (secret.Length > 2048 || token.Length > 2048)
                return "Verifica que el Client Secret y el Refresh Token correspondan a las credenciales de Zoho.";

            if (stored is null)
            {
                stored = new ZohoBooksConnection();
                db.ZohoBooksConnections.Add(stored);
            }
            stored.DataCenter = dataCenter;
            stored.OrganizationId = organizationId;
            stored.ClientId = clientId;
            stored.ClientSecretProtected = _secretProtection.Protect(secret);
            stored.RefreshTokenProtected = _refreshProtection.Protect(token);
            stored.Revision = Guid.NewGuid();
            await db.SaveChangesAsync(ct);
            return null;
        }
        catch (DbUpdateConcurrencyException)
        {
            return "Otra sesión cambió la configuración. Recarga la página antes de guardar.";
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return "Otra sesión guardó la conexión. Recarga la página antes de guardar.";
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            return "Falta aplicar la actualización de base de datos para guardar la conexión a Zoho Books.";
        }
    }

    private ZohoBooksCredentials ReadStored(ZohoBooksConnection row) => new(row.DataCenter, row.OrganizationId,
        row.ClientId, ReadSecret(_secretProtection, row.ClientSecretProtected), ReadSecret(_refreshProtection, row.RefreshTokenProtected), row.Revision);

    private static string ReadSecret(IDataProtector protector, string ciphertext)
    {
        if (string.IsNullOrEmpty(ciphertext)) return "";
        try { return protector.Unprotect(ciphertext); }
        catch (CryptographicException) { return ""; }
    }
}

internal sealed class ZohoBooksCredentials(string dataCenter, string organizationId, string clientId, string clientSecret,
    string refreshToken, Guid revision)
{
    public string DataCenter { get; } = dataCenter;
    public string OrganizationId { get; } = organizationId;
    public string ClientId { get; } = clientId;
    public string ClientSecret { get; } = clientSecret;
    public string RefreshToken { get; } = refreshToken;
    public Guid Revision { get; } = revision;

    public bool IsConfigured => IsDataCenter(DataCenter) && IsNumericId(OrganizationId) && ClientId.Length > 0
        && ClientSecret.Length > 0 && RefreshToken.Length > 0;

    public Uri TokenEndpoint => new($"https://accounts.zoho.{DataCenter}/oauth/v2/token");
    public Uri ApiRoot => new($"https://www.zohoapis.{DataCenter}/books/v3/");

    public static ZohoBooksCredentials FromEnvironment(IConfiguration configuration)
    {
        var section = configuration.GetSection("ZohoBooks");
        return new((section["DataCenter"] ?? "com").Trim().ToLowerInvariant(), section["OrganizationId"]?.Trim() ?? "",
            section["ClientId"]?.Trim() ?? "", section["ClientSecret"]?.Trim() ?? "", section["RefreshToken"]?.Trim() ?? "", Guid.Empty);
    }

    public static bool IsDataCenter(string region) => region is "com" or "eu" or "in" or "com.au" or "jp" or "ca" or "com.cn" or "sa" or "ae";
    public static bool IsNumericId(string? value) => value is { Length: > 0 and <= 32 } && value.All(char.IsAsciiDigit);
}
