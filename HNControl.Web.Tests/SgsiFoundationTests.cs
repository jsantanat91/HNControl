using System.Security.Claims;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using HNControl.Web.Services.Mobile;
using HNControl.Web.Services.SecurityManagement;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

internal static class SgsiFoundationTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var phase1 = new ModuleAvailability(new ConfigurationBuilder().Build());
        var phase2 = new ModuleAvailability(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Sgsi:Phase2Enabled"] = "true" }).Build());
        check(phase1.IsPathEnabled("/InternalDocuments") && phase1.IsPathEnabled("/SecurityManagement")
            && !phase1.IsPathEnabled("/SecurityManagement/Operations") && !phase1.IsPathEnabled("/SecurityManagement/Audit")
            && phase2.IsPathEnabled("/SecurityManagement/Operations") && phase2.IsActionEnabled(AppActions.SecurityManagementAudit),
            "SGSI: la biblioteca y el registro se habilitan antes de las operaciones de fase 2");
        var path = Path.Combine(Path.GetTempPath(), $"sgsi_jwt_{Guid.NewGuid():N}");
        try
        {
            var keyA = MobileJwtSecurity.SigningKey(null, path);
            var keyB = MobileJwtSecurity.SigningKey(null, path);
            check(keyA.Key.Length == 64 && keyA.Key.SequenceEqual(keyB.Key),
                "SGSI: la llave de firma móvil se conserva durante reinicios en el volumen de claves");
        }
        finally
        {
            File.Delete(Path.Combine(path, "hn-mobile-signing-key"));
            Directory.Delete(path);
        }

        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var registrations = new ServiceCollection();
        registrations.AddLogging();
        registrations.AddDbContext<ApplicationDbContext>(o => o.UseSqlite(connection));
        registrations.AddIdentityCore<ApplicationUser>().AddRoles<IdentityRole>().AddEntityFrameworkStores<ApplicationDbContext>();
        await using var provider = registrations.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<ApplicationDbContext>();
        await db.Database.EnsureCreatedAsync();
        var users = services.GetRequiredService<UserManager<ApplicationUser>>();
        var roles = services.GetRequiredService<RoleManager<IdentityRole>>();
        var employee = new ApplicationUser { UserName = "test@example.test", Email = "test@example.test" };
        await roles.CreateAsync(new IdentityRole(AppRoles.Employee));
        await users.CreateAsync(employee);
        await users.AddToRoleAsync(employee, AppRoles.Employee);
        var profile = new EmployeeProfile { UserId = employee.Id, FullName = "Prueba SGSI", IsActive = true };
        db.Add(profile);
        await db.SaveChangesAsync();
        var originalStamp = MobileJwtSecurity.SessionStamp(employee);
        var ctx = new DefaultHttpContext { RequestServices = services };
        TokenValidatedContext Session(string stamp) => new(ctx,
            new AuthenticationScheme("Bearer", null, typeof(JwtBearerHandler)), new JwtBearerOptions())
        {
            Principal = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim(ClaimTypes.NameIdentifier, employee.Id),
                new Claim(MobileJwtSecurity.StampClaim, stamp),
                new Claim(ClaimTypes.Role, AppRoles.Admin)
            ], "Bearer"))
        };
        var active = Session(originalStamp);
        await MobileJwtSecurity.ValidateSessionAsync(active);
        check(active.Result?.Failure is null && active.Principal?.IsInRole(AppRoles.Employee) == true
            && active.Principal?.IsInRole(AppRoles.Admin) == false,
            "SGSI: API móvil usa el rol actual al validar la sesión");
        profile.IsActive = false;
        await db.SaveChangesAsync();
        var inactive = Session(originalStamp);
        await MobileJwtSecurity.ValidateSessionAsync(inactive);
        check(inactive.Result?.Failure is not null, "SGSI: una cuenta de baja pierde acceso con su sesión móvil anterior");
        await users.UpdateSecurityStampAsync(employee);
        profile.IsActive = true;
        await db.SaveChangesAsync();
        var revoked = Session(originalStamp);
        await MobileJwtSecurity.ValidateSessionAsync(revoked);
        check(revoked.Result?.Failure is not null, "SGSI: la reactivación no restaura una sesión previa a la baja");

        var audit = new SgsiAuditWriter(db, new HttpContextAccessor { HttpContext = ctx }, NullLogger<SgsiAuditWriter>.Instance);
        await audit.RecordAsync(active.Principal!, "Control", "Employee.Offboard", employee.Id, true);
        var entry = await db.Set<SgsiAuditEvent>().SingleAsync();
        check(entry.ActorId == employee.Id && entry.SubjectId == employee.Id && entry.Succeeded && entry.TraceId == ctx.TraceIdentifier,
            "SGSI: la evidencia registra actor, referencia, resultado y correlación");
        var inventory = new ServiceInventoryService(db, new EphemeralDataProtectionProvider(), new TestActions(), phase2);
        check(!await inventory.CanCopyPasswordAsync(active.Principal!, allowEmployee: true),
            "SGSI: fase 2 exige permiso específico para copiar credenciales desde la APK");
    }

    private sealed class TestActions : IActionAccessService
    {
        public Task<bool> HasActionAsync(ClaimsPrincipal user, string actionKey) => Task.FromResult(false);
        public Task<HashSet<string>> GetAllowedActionsAsync(ClaimsPrincipal user) => Task.FromResult(new HashSet<string>());
    }
}
