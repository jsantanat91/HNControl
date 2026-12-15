using HNControl.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Services;

public sealed class EmployeeWelcomeService(ApplicationDbContext db, SmtpEmailSender mail,
    IConfiguration configuration, ILogger<EmployeeWelcomeService> logger)
{
    public enum Result { Sent, AlreadyStarted, Ineligible, Failed, Unconfirmed }

    public async Task<Result> SendAsync(string userId)
    {
        var active = db.EmployeeProfiles.Where(x => x.UserId == userId && x.IsActive);
        var employee = await active.AsNoTracking().Select(x => new { x.FullName }).SingleOrDefaultAsync();
        var email = await db.Users.Where(x => x.Id == userId && x.EmailConfirmed).Select(x => x.Email).SingleOrDefaultAsync();
        if (employee is null || !ClientCommunicationTemplates.IsEmail(email)) return Result.Ineligible;

        var portal = PublicHttpsUrl(configuration["PublicLinks:BaseUrl"])
            ?? PublicHttpsUrl(await db.SystemConfigurations.AsNoTracking().OrderByDescending(x => x.UpdatedAt)
                .Select(x => x.PublicBaseUrl).FirstOrDefaultAsync())
            ?? "https://control.hubnet-solutions.net";
        var body = ClientCommunicationTemplates.Layout("Bienvenida a HN Control", $"""
            <p>Hola, <strong>{ClientCommunicationTemplates.E(employee.FullName)}</strong>.</p>
            <p>En HN Control puedes consultar tu ficha, tus vacaciones y tu desempeño. Según tu rol, también podrás registrar viáticos, atender órdenes de servicio y acceder a los módulos de tu equipo.</p>
            <p>Ingresa con <strong>{ClientCommunicationTemplates.E(email)}</strong> y la contraseña que te entregue Administración. En tu primer acceso puedes cambiarla desde <strong>Cambiar contraseña</strong>.</p>
            <p><a href="{ClientCommunicationTemplates.E(portal + "/Account/Login")}" style="display:inline-block;background:#086db4;color:#fff;padding:10px 16px;border-radius:5px">Entrar a HN Control</a></p>
            <p>Si tienes dudas sobre tus accesos, contacta a Administración.</p>
            """, "Administración · HN Control");

        var claimed = await active.Where(x => x.WelcomeStartedAt == null && x.WelcomeSentAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.WelcomeStartedAt, DateTime.UtcNow));
        if (claimed == 0) return Result.AlreadyStarted;

        try
        {
            await mail.SendOnceConfirmedAsync(email!, "HN Control · Bienvenida", body);
        }
        catch (SmtpEmailSender.UnconfirmedSmtpDeliveryException ex)
        {
            logger.LogWarning(ex, "Envío de bienvenida sin confirmación para {UserId}", userId);
            return Result.Unconfirmed;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Falló el correo de bienvenida para {UserId}", userId);
            await db.EmployeeProfiles.Where(x => x.UserId == userId && x.WelcomeSentAt == null)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.WelcomeStartedAt, (DateTime?)null));
            return Result.Failed;
        }

        await db.EmployeeProfiles.Where(x => x.UserId == userId)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.WelcomeSentAt, DateTime.UtcNow));
        return Result.Sent;
    }

    private static string? PublicHttpsUrl(string? value)
        => Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var site)
            && site.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(site.UserInfo)
            && string.IsNullOrEmpty(site.Query) && string.IsNullOrEmpty(site.Fragment)
            ? site.AbsoluteUri.TrimEnd('/') : null;

    public static string Message(Result result) => result switch
    {
        Result.Sent => "Correo de bienvenida enviado.",
        Result.AlreadyStarted => "La bienvenida ya se registró o su envío está en confirmación.",
        Result.Ineligible => "La bienvenida requiere una cuenta activa con correo confirmado.",
        Result.Failed => "El correo de bienvenida no salió. Puedes reintentarlo desde la ficha.",
        _ => "La bienvenida quedó pendiente de confirmación. Consulta el registro de correo."
    };
}
