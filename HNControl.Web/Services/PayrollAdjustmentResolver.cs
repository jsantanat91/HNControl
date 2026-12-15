using HNControl.Web.Data;
using HNControl.Web.Models;
using Microsoft.EntityFrameworkCore;
namespace HNControl.Web.Services;

public static class PayrollAdjustmentResolver
{
    public static async Task<(decimal deductions, decimal bonuses, List<PayrollAdjustmentLine> lines)> CalculateAsync(
        ApplicationDbContext db, string userId, decimal baseQuincenal, decimal estimatedQuincenal, DateTime periodStart, DateTime periodEnd)
    {
        // Payroll periods are calendar dates. Preserve the day while supplying UTC to timestamptz queries.
        periodStart = TimeUtil.UtcDate(periodStart);
        periodEnd = TimeUtil.UtcDate(periodEnd);
        var (firstClose, lastClose) = PayrollPeriods.EquivalentCloses(periodStart, periodEnd);
        var applied = await db.EmployeeDeductionApplications.AsNoTracking()
            .Where(x => x.UserId == userId && x.PeriodStart == periodStart && x.PeriodEnd >= firstClose && x.PeriodEnd <= lastClose)
            .OrderByDescending(x => x.PeriodEnd).ThenBy(x => x.CreatedAt).ToListAsync();
        applied = applied.DistinctBy(x => x.DeductionId).ToList();
        var appliedIds = applied.Select(x => x.DeductionId).ToList();
        var active = await db.EmployeeDeductions
            .AsNoTracking()
            .Where(d => d.UserId == userId && d.IsActive && !appliedIds.Contains(d.Id))
            .Where(d => d.StartDate <= periodEnd && (d.EndDate == null || d.EndDate >= periodStart))
            .ToListAsync();

        var (deductions, bonuses, lines) = PayrollDeductionMath.CalculateTotals(active, baseQuincenal, estimatedQuincenal, periodStart, lastClose);
        foreach (var row in applied)
        {
            if (row.Direction == EmployeeDeductionDirection.Bonus) bonuses += row.Amount; else deductions += row.Amount;
            lines.Add(new PayrollAdjustmentLine(row.Concept, row.Direction == EmployeeDeductionDirection.Bonus ? "Bono" : "Deduccion", row.Amount));
        }
        return (Math.Round(deductions, 2), Math.Round(bonuses, 2), lines);
    }
}
