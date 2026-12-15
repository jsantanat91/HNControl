using HNControl.Web.Data;
using HNControl.Web.Models;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Services;

public sealed class PayrollLoanPlan
{
    private readonly int firstMonth;
    private readonly bool firstPaymentInSecondHalf;
    private readonly bool monthly;
    private readonly long centsPerPayment;
    private readonly long extraCents;

    private PayrollLoanPlan(decimal total, int count, DateTime start, bool monthly, bool secondHalf)
    {
        Total = total;
        Count = count;
        firstMonth = (start.Year - 1) * 12 + start.Month - 1;
        firstPaymentInSecondHalf = secondHalf;
        this.monthly = monthly;
        centsPerPayment = Math.DivRem((long)(total * 100), count, out extraCents);
    }

    public decimal Total { get; }
    public int Count { get; }
    public DateTime StartDate
    {
        get
        {
            var first = PaymentDate(0);
            return new DateTime(first.Year, first.Month, firstPaymentInSecondHalf ? 16 : 1);
        }
    }
    public DateTime EndDate => PaymentDate(Count - 1);

    public static PayrollLoanPlan? Create(decimal? total, int? count, DateTime? start,
        EmployeeDeductionFrequency frequency, EmployeeDeductionApplyOnHalf? half)
    {
        if (total is not (> 0 and <= 99999999) || total != Math.Round(total.Value, 2)
            || count is not (>= 1 and <= 1200) || total * 100 < count || start is null
            || !Enum.IsDefined(frequency) || (half.HasValue && !Enum.IsDefined(half.Value)))
            return null;

        var monthly = frequency == EmployeeDeductionFrequency.Monthly;
        var secondHalf = monthly ? half == EmployeeDeductionApplyOnHalf.Second : start.Value.Day > 15;
        var plan = new PayrollLoanPlan(total.Value, count.Value, start.Value, monthly, secondHalf);
        // The first eligible monthly payroll must be on or after the requested date.
        if (monthly && plan.PaymentDate(0) < start.Value.Date)
        {
            if (start.Value.Year == 9999 && start.Value.Month == 12) return null;
            plan = new PayrollLoanPlan(total.Value, count.Value, start.Value.AddMonths(1), monthly, secondHalf);
        }

        return plan.MonthAndHalf(plan.Count - 1).Month < 9999 * 12 ? plan : null;
    }

    public static PayrollLoanPlan? FromAdjustment(EmployeeDeduction adjustment) => adjustment.AutomaticInstallments
        ? Create(adjustment.TotalAmount, adjustment.TermCount, adjustment.StartDate, adjustment.Frequency, adjustment.ApplyOnHalf)
        : null;

    public DateTime PaymentDate(int index)
    {
        var (monthIndex, secondHalf) = MonthAndHalf(index);
        var year = monthIndex / 12 + 1;
        var month = monthIndex % 12 + 1;
        return new DateTime(year, month, secondHalf ? DateTime.DaysInMonth(year, month) : 15);
    }

    public int IndexOf(DateTime periodEnd)
    {
        var secondHalf = periodEnd.Day > 15;
        var months = (periodEnd.Year - 1) * 12 + periodEnd.Month - 1 - firstMonth;
        if (monthly && secondHalf != firstPaymentInSecondHalf) return -1;
        return monthly ? months : months * 2 + (secondHalf ? 1 : 0) - (firstPaymentInSecondHalf ? 1 : 0);
    }

    public decimal AmountAt(int index) => index >= 0 && index < Count
        ? (centsPerPayment + (index < extraCents ? 1 : 0)) / 100m
        : 0m;

    public decimal RemainingAfter(int index)
    {
        var count = Math.Clamp(index + 1, 0, Count);
        return Total - (count * centsPerPayment + Math.Min(count, extraCents)) / 100m;
    }

    public async Task<bool> IncludesConfirmedPayrollAsync(ApplicationDbContext db, string userId)
    {
        var start = TimeUtil.UtcDate(StartDate);
        var end = TimeUtil.UtcDate(EndDate);
        var paidPeriods = await db.PayrollReceiptDispatches.AsNoTracking()
            .Where(x => x.UserId == userId && x.IsSent && x.PeriodEnd >= start && x.PeriodEnd <= end)
            .Select(x => x.PeriodEnd).ToListAsync();
        return paidPeriods.Any(date => AmountAt(IndexOf(date)) > 0m);
    }

    private (int Month, bool SecondHalf) MonthAndHalf(int index)
    {
        var offset = index + (firstPaymentInSecondHalf ? 1 : 0);
        return monthly ? (firstMonth + index, firstPaymentInSecondHalf) : (firstMonth + offset / 2, offset % 2 == 1);
    }
}
