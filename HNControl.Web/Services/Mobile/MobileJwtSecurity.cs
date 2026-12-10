using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using HNControl.Web.Data;
using HNControl.Web.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace HNControl.Web.Services.Mobile;

public static class MobileJwtSecurity
{
    public const string StampClaim = "hn_session";
    private const string RetiredKey = "DEV_ONLY_CHANGE_THIS_KEY_32_CHARS_MIN";

    public static SymmetricSecurityKey SigningKey(string? configured, string keyDirectory)
    {
        var key = configured?.Trim();
        if (!string.IsNullOrEmpty(key) && key != RetiredKey)
        {
            if (Encoding.UTF8.GetByteCount(key) < 32)
                throw new InvalidOperationException("La clave de firma de la API móvil debe tener al menos 32 bytes.");
            return new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key));
        }

        Directory.CreateDirectory(keyDirectory);
        var path = Path.Combine(keyDirectory, "hn-mobile-signing-key");
        if (!File.Exists(path))
        {
            var temporary = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using (var stream = new FileStream(temporary, options)) stream.Write(RandomNumberGenerator.GetBytes(64));
                try { File.Move(temporary, path); }
                catch (IOException) when (File.Exists(path)) { }
            }
            finally { File.Delete(temporary); }
        }
        var saved = File.ReadAllBytes(path);
        if (saved.Length != 64) throw new InvalidOperationException("La llave persistente de la API móvil está incompleta.");
        return new SymmetricSecurityKey(saved);
    }

    public static string SessionStamp(ApplicationUser user) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(user.SecurityStamp ?? "")));

    public static async Task ValidateSessionAsync(TokenValidatedContext context)
    {
        var principal = context.Principal;
        var id = principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        var stamp = principal?.FindFirstValue(StampClaim);
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(stamp) || principal?.Identity is not ClaimsIdentity identity)
        {
            context.Fail("Sesión móvil inválida.");
            return;
        }

        var users = context.HttpContext.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
        var db = context.HttpContext.RequestServices.GetRequiredService<ApplicationDbContext>();
        var user = await users.FindByIdAsync(id);
        if (user is null || string.IsNullOrEmpty(user.SecurityStamp)
            || !string.Equals(stamp, SessionStamp(user), StringComparison.Ordinal)
            || await db.EmployeeProfiles.AnyAsync(x => x.UserId == id && !x.IsActive, context.HttpContext.RequestAborted))
        {
            context.Fail("Sesión móvil revocada.");
            return;
        }
        foreach (var claim in identity.FindAll(identity.RoleClaimType).ToArray()) identity.RemoveClaim(claim);
        foreach (var role in await users.GetRolesAsync(user)) identity.AddClaim(new Claim(identity.RoleClaimType, role));
    }
}
