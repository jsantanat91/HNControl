using System.Reflection;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using HNControl.Web.Controllers.Integrations;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

internal static class CheckInIntegrationTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var key = new string('k', 64);
        check(CheckInIntegrationAuth.Matches(key, key) && !CheckInIntegrationAuth.Matches(key, new string('K', 64))
            && !CheckInIntegrationAuth.Matches(null, key) && !CheckInIntegrationAuth.Matches("short", "short")
            && !CheckInIntegrationAuth.Matches(new string('k', 513), new string('k', 513)),
            "Check-In: credencial exacta de 32–512 caracteres; configuración ausente y claves cortas se rechazan.");

        async Task<AuthorizationFilterContext> Auth(bool enabled, string? configured, string? header, bool webAdmin = false)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                { ["CheckInIntegration:Enabled"] = enabled.ToString(), ["CheckInIntegration:ApiKey"] = configured }).Build();
            var http = new DefaultHttpContext();
            if (header != null) http.Request.Headers.Authorization = header;
            if (webAdmin) http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, AppRoles.SuperAdmin)], "cookie"));
            var context = new AuthorizationFilterContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), []);
            await new CheckInIntegrationAuth(config).OnAuthorizationAsync(context);
            return context;
        }
        check((await Auth(false, key, "Bearer " + key)).Result is ObjectResult { StatusCode: 503 }
            && (await Auth(true, null, "Bearer " + key)).Result is ObjectResult { StatusCode: 503 }
            && (await Auth(true, "short", "Bearer short")).Result is ObjectResult { StatusCode: 503 },
            "Check-In: integración deshabilitada por defecto y cierre ante configuración incompleta.");
        check((await Auth(true, key, null, true)).Result is UnauthorizedObjectResult
            && (await Auth(true, key, "Basic " + key)).Result is UnauthorizedObjectResult
            && (await Auth(true, key, "Bearer incorrecta")).Result is UnauthorizedObjectResult
            && (await Auth(true, key, "Bearer " + key + ", Bearer " + key)).Result is UnauthorizedObjectResult
            && (await Auth(true, key, "Bearer " + key)).Result == null,
            "Check-In: solo Bearer dedicado; sesión de superadmin, esquema incorrecto y cabeceras múltiples no autorizan.");
        var denied = await Auth(true, key, null);
        check(denied.HttpContext.Response.Headers.CacheControl == "no-store"
            && denied.HttpContext.Response.Headers.WWWAuthenticate == "Bearer",
            "Check-In: errores de autenticación sin caché y desafío Bearer.");
        var methods = typeof(CheckInController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        check(methods.Length == 4 && methods.All(m => m.GetCustomAttribute<HttpGetAttribute>() != null)
            && typeof(CheckInController).GetCustomAttributes<ServiceFilterAttribute>().Single().ServiceType == typeof(CheckInIntegrationAuth),
            "Check-In: todas las rutas son GET y comparten filtro de credencial obligatorio.");

        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var a = new Client { ClientCode = "HN-QA-A", Name = "Cliente QA A", Rfc = "SECRET-RFC", BillingEmail = "private@example.test" };
        var b = new Client { ClientCode = "HN-QA-B", Name = "Cliente QA B", IsActive = false };
        var prospect = new Client { ClientCode = "HN-QA-LEAD", Name = "Cliente QA prospecto", IsTemporaryLead = true };
        var active = new ClientServiceContract { ClientId = a.Id, Label = "Check-In operativo", ContractNumber = "QA-CONTRACT-1", Branch = "Matriz",
            PortalPasswordProtected = "SECRET-PASSWORD", Notes = "SECRET-NOTES", AccountNumber = "SECRET-ACCOUNT", MonthlyAmount = 990m };
        var expired = new ClientServiceContract { ClientId = a.Id, Label = "Terminado", ContractEndDate = DateTime.UtcNow.Date.AddDays(-1) };
        var future = new ClientServiceContract { ClientId = a.Id, Label = "Próximo", ContractStartDate = DateTime.UtcNow.Date.AddDays(1) };
        var inactive = new ClientServiceContract { ClientId = b.Id, Label = "Servicio inactivo" };
        var leadContract = new ClientServiceContract { ClientId = prospect.Id, Label = "Borrador" };
        var plan = new BillingInvoicePlan { ClientId = a.Id, ClientServiceContractId = active.Id, Status = BillingPlanStatus.Active };
        var pausedPlan = new BillingInvoicePlan { ClientId = a.Id, ClientServiceContractId = expired.Id, Status = BillingPlanStatus.Paused };
        var wrongClientPlan = new BillingInvoicePlan { ClientId = b.Id, ClientServiceContractId = future.Id, Status = BillingPlanStatus.Paused };
        db.Clients.AddRange(a, b, prospect);
        db.ClientServiceContracts.AddRange(active, expired, future, inactive, leadContract);
        db.BillingInvoicePlans.AddRange(plan, pausedPlan, wrongClientPlan);
        db.BillingInvoiceRuns.AddRange(
            new BillingInvoiceRun { PlanId = plan.Id, Status = BillingRunStatus.Sent, CfdiStatus = BillingCfdiStatus.Vigente, IsPaid = false, SentAt = DateTime.UtcNow },
            new BillingInvoiceRun { PlanId = plan.Id, ScheduledFor = DateTime.UtcNow.Date.AddMonths(-1), Status = BillingRunStatus.Sent, CfdiStatus = BillingCfdiStatus.Cancelled, IsPaid = false },
            new BillingInvoiceRun { PlanId = pausedPlan.Id, Status = BillingRunStatus.Sent, CfdiStatus = BillingCfdiStatus.Cancelled, IsPaid = false },
            new BillingInvoiceRun { PlanId = pausedPlan.Id, ScheduledFor = DateTime.UtcNow.Date.AddMonths(1), Status = BillingRunStatus.Scheduled, CfdiStatus = BillingCfdiStatus.Vigente, IsPaid = false },
            new BillingInvoiceRun { PlanId = wrongClientPlan.Id, Status = BillingRunStatus.Sent, CfdiStatus = BillingCfdiStatus.Vigente, IsPaid = false });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var controller = new CheckInController(db);
        static JsonElement Json(IActionResult result) => JsonSerializer.SerializeToElement(((OkObjectResult)result).Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        check(await controller.Search() is BadRequestObjectResult && await controller.Search("a") is BadRequestObjectResult
            && await controller.Search(new string('a', 121)) is BadRequestObjectResult
            && await controller.Search("QA", pageSize: 51) is BadRequestObjectResult
            && await controller.Search("QA", page: int.MaxValue) is BadRequestObjectResult,
            "Check-In: no hay volcado sin búsqueda y se limita longitud, tamaño de página y desplazamiento.");
        var search = Json(await controller.Search("  qA  ", pageSize: 1));
        check(search.GetProperty("total").GetInt32() == 2 && search.GetProperty("items").GetArrayLength() == 1
            && Json(await controller.Search("HN-QA-B")).GetProperty("items")[0].GetProperty("status").GetString() == "inactive",
            "Check-In: búsqueda insensible a mayúsculas, paginada y sin prospectos; inactivos visibles para reconciliar.");
        check(await controller.Contracts(prospect.Id) is NotFoundResult && await controller.Contract(a.Id, inactive.Id) is NotFoundResult
            && await controller.Contract(b.Id, active.Id) is NotFoundResult && await controller.Contract(Guid.NewGuid(), active.Id) is NotFoundResult,
            "Check-In: contrato ajeno, cliente desconocido y prospecto no se pueden vincular.");
        var list = Json(await controller.Contracts(a.Id, pageSize: 2));
        check(list.GetProperty("total").GetInt32() == 3 && list.GetProperty("items").GetArrayLength() == 2
            && list.GetProperty("customer").GetProperty("id").GetGuid() == a.Id,
            "Check-In: contratos paginados y asociados a su cliente real.");
        var item = Json(await controller.Contract(a.Id, active.Id)).GetProperty("contract");
        var billing = item.GetProperty("billing");
        check(item.GetProperty("id").GetGuid() == active.Id && item.GetProperty("serviceId").GetGuid() == active.Id
            && item.GetProperty("status").GetString() == "active" && billing.GetProperty("status").GetString() == "active"
            && billing.GetProperty("activePlanCount").GetInt32() == 1 && billing.GetProperty("hasUnpaidIssuedInvoices").GetBoolean(),
            "Check-In: IDs estables, contrato activo y resumen local de comprobantes emitidos vigentes sin pago.");
        check(Json(await controller.Contract(a.Id, expired.Id)).GetProperty("contract").GetProperty("status").GetString() == "expired"
            && Json(await controller.Contract(a.Id, future.Id)).GetProperty("contract").GetProperty("status").GetString() == "scheduled"
            && Json(await controller.Contract(b.Id, inactive.Id)).GetProperty("contract").GetProperty("status").GetString() == "customer_inactive",
            "Check-In: vigencia de fechas y cliente inactivo sin inventar una autorización operativa.");
        check(Json(await controller.Contract(a.Id, future.Id)).GetProperty("contract").GetProperty("billing").GetProperty("planCount").GetInt32() == 0,
            "Check-In: planes inconsistentes de otro cliente no contaminan el resumen comercial.");
        var pausedBilling = Json(await controller.Contract(a.Id, expired.Id)).GetProperty("contract").GetProperty("billing");
        check(pausedBilling.GetProperty("status").GetString() == "paused" && !pausedBilling.GetProperty("hasUnpaidIssuedInvoices").GetBoolean()
            && pausedBilling.GetProperty("lastIssuedAt").ValueKind == JsonValueKind.Null,
            "Check-In: facturas canceladas o todavía programadas no se presentan como comprobantes emitidos pendientes.");
        var all = search.ToString() + list + item;
        check(!all.Contains("SECRET") && !all.Contains("private@example.test") && !all.Contains("monthlyAmount", StringComparison.OrdinalIgnoreCase)
            && !all.Contains("portalPassword", StringComparison.OrdinalIgnoreCase) && !all.Contains("fiscal", StringComparison.OrdinalIgnoreCase),
            "Check-In: proyecciones explícitas sin claves, datos bancarios, RFC, correos, notas, precios o entidades completas.");
        check(!db.ChangeTracker.Entries().Any() && await db.Clients.CountAsync() == 3 && await db.BillingInvoiceRuns.CountAsync() == 5,
            "Check-In: consultas sin seguimiento ni escrituras comerciales.");

        // Real MVC routing/filter verification in a disposable loopback-only host; never starts Control's production bootstrap.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "IntegrationTest" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            { ["CheckInIntegration:Enabled"] = "true", ["CheckInIntegration:ApiKey"] = key });
        builder.Services.AddSingleton(db);
        builder.Services.AddScoped<CheckInIntegrationAuth>();
        builder.Services.AddControllers().AddApplicationPart(typeof(CheckInController).Assembly);
        builder.Services.AddRateLimiter(options => options.AddFixedWindowLimiter("checkin-integration", o =>
            { o.PermitLimit = 120; o.Window = TimeSpan.FromMinutes(1); o.QueueLimit = 0; }));
        await using var host = builder.Build();
        host.UseRateLimiter();
        host.MapControllers();
        await host.StartAsync();
        try
        {
            var address = host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(10) };
            using var unauthenticated = await http.GetAsync("/api/integrations/checkin/v1/capabilities");
            check(unauthenticated.StatusCode == HttpStatusCode.Unauthorized && unauthenticated.Headers.CacheControl?.NoStore == true,
                "Check-In HTTP: MVC aplica credencial y no-store sin depender de llamadas directas al controlador.");
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await http.GetAsync($"/api/integrations/checkin/v1/customers/{a.Id}/contracts/{active.Id}");
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            check(response.StatusCode == HttpStatusCode.OK && json.RootElement.GetProperty("contract").GetProperty("id").GetGuid() == active.Id,
                "Check-In HTTP: ruta versionada devuelve el contrato exacto con Bearer válido y nombres camelCase.");
            using var write = await http.PostAsync("/api/integrations/checkin/v1/customers", new StringContent("{}"));
            check(write.StatusCode == HttpStatusCode.MethodNotAllowed,
                "Check-In HTTP: no existe endpoint de escritura comercial.");
        }
        finally { await host.StopAsync(); }
    }
}
