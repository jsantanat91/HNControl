using HNControl.Web.Data;
using HNControl.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Services;

public class PayrollReceiptService : IPayrollReceiptService
{
    private readonly ApplicationDbContext _db;
    private readonly IConfiguration _cfg;

    public PayrollReceiptService(ApplicationDbContext db, IConfiguration cfg)
    {
        _db = db;
        _cfg = cfg;
    }

    public async Task<PayrollReceiptData?> BuildAsync(string userId, DateTime periodStart, DateTime periodEnd, DateTime payrollDate)
    {
        var profile = await _db.EmployeeProfiles.AsNoTracking()
            .FirstOrDefaultAsync(x => x.UserId == userId);
        if (profile == null) return null;

        var pStart = TimeUtil.UtcDate(periodStart);
        var pEnd = TimeUtil.UtcDate(periodEnd);
        var pDate = TimeUtil.UtcDate(payrollDate);
        var (firstClose, lastClose) = PayrollPeriods.EquivalentCloses(pStart, pEnd);
        var recordedPayment = await _db.PayrollReceiptDispatches.AsNoTracking()
            .Where(x => x.UserId == userId && x.IsSent && x.PeriodStart == pStart
                && x.PeriodEnd >= firstClose && x.PeriodEnd <= lastClose)
            .OrderByDescending(x => x.SentAt).Select(x => (DateTime?)x.PayrollDate).FirstOrDefaultAsync();
        var pStartUtc = TimeUtil.UtcDate(pStart);
        var pEndUtc = TimeUtil.UtcDate(pEnd);

        var review = await _db.PerformanceReviews
            .AsNoTracking()
            .Where(r => r.UserId == userId
                        && r.PeriodStart >= pStartUtc && r.PeriodStart < pStartUtc.AddDays(1)
                        && r.PeriodEnd >= pEndUtc && r.PeriodEnd < pEndUtc.AddDays(1))
            .OrderByDescending(r => r.UpdatedAt)
            .FirstOrDefaultAsync();

        if (review == null)
        {
            review = await _db.PerformanceReviews
                .AsNoTracking()
                .Where(r => r.UserId == userId)
                .OrderByDescending(r => r.PeriodStart)
                .ThenByDescending(r => r.UpdatedAt)
                .FirstOrDefaultAsync();
        }

        var vp = review?.VariablePercent ?? 0m;
        if (vp < 0m) vp = 0m;
        if (vp > 1m) vp = 1m;

        var baseQ = Math.Round(profile.SalaryBase / 2m, 2);
        var fixed80 = Math.Round(baseQ * 0.80m, 2);
        var max20 = Math.Round(baseQ * 0.20m, 2);
        var variableAmount = Math.Round(max20 * vp, 2);
        var grossEstimated = Math.Round(fixed80 + variableAmount, 2);

        var (deductions, bonuses, lines) = await CalcPayrollAdjustmentsAsync(userId, baseQ, grossEstimated, pStart, pEnd);
        var net = Math.Max(0m, Math.Round(grossEstimated - deductions + bonuses, 2));

        var imss = BuildImssLines(baseQ);

        return new PayrollReceiptData
        {
            UserId = userId,
            FullName = profile.FullName,
            Email = profile.Email,
            Position = profile.Position,
            EmployeeNumber = profile.EmployeeNumber ?? "",
            Nss = profile.Nss,
            PeriodStart = pStart,
            PeriodEnd = pEnd,
            PayrollDate = recordedPayment ?? pDate,
            IsPaymentRecorded = recordedPayment.HasValue,
            SalaryBaseMonthly = profile.SalaryBase,
            BaseQuincenal = baseQ,
            Fixed80 = fixed80,
            Max20 = max20,
            VariablePercent = vp,
            VariableAmount = variableAmount,
            GrossEstimated = grossEstimated,
            Deductions = deductions,
            Bonuses = bonuses,
            NetEstimated = net,
            AppliedAdjustments = lines,
            ImssLines = imss
        };
    }

    public byte[] RenderPdf(PayrollReceiptData data)
    {
        var company = (_cfg["Branding:CompanyName"] ?? "HN Solutions").Trim();
        var footer = _cfg["Branding:ReportFooter"] ?? "HN Control";
        return new PayrollReceiptReport(data, company, footer, LoadLogoBytes()).Render();
    }

    private async Task<(decimal deductions, decimal bonuses, List<PayrollAdjustmentLine> lines)> CalcPayrollAdjustmentsAsync(
        string userId, decimal baseQuincenal, decimal estimatedQuincenal, DateTime periodStart, DateTime periodEnd)
    {
        return await PayrollAdjustmentResolver.CalculateAsync(_db, userId, baseQuincenal, estimatedQuincenal, periodStart, periodEnd);
    }

    private static List<PayrollImssLine> BuildImssLines(decimal baseQuincenal)
    {
        // Tasas aproximadas de referencia para simulación de recibo.
        // Se aplican sobre base quincenal para mostrar desglose patrón/empleado.
        var rates = new List<(string Concept, decimal EmployerRate, decimal EmployeeRate)>
        {
            ("Cesantía y vejez", 3.150m, 1.125m),
            ("Invalidez y vida", 1.750m, 0.625m),
            ("Enfermedades y maternidad", 1.050m, 0.400m),
            ("Riesgo de trabajo", 0.543m, 0.000m)
        };

        return rates.Select(x => new PayrollImssLine(
            x.Concept,
            x.EmployerRate,
            x.EmployeeRate,
            Math.Round(baseQuincenal * (x.EmployerRate / 100m), 2),
            Math.Round(baseQuincenal * (x.EmployeeRate / 100m), 2)))
            .ToList();
    }

    private byte[]? LoadLogoBytes()
    {
        var configured = (_cfg["Branding:LogoPath"] ?? "").Trim();
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configured))
            candidates.Add(configured);
        candidates.Add("assets/logo.png");
        candidates.Add("wwwroot/assets/logo.png");
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "assets", "logo.png"));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "wwwroot", "assets", "logo.png"));
        candidates.Add(Path.Combine(Directory.GetCurrentDirectory(), "assets", "logo.png"));
        candidates.Add(Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", "assets", "logo.png"));

        foreach (var path in candidates.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct())
        {
            try
            {
                if (File.Exists(path))
                    return File.ReadAllBytes(path);
            }
            catch { }
        }
        return null;
    }

}
