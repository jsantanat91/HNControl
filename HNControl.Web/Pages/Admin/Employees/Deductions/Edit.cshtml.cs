using System.ComponentModel.DataAnnotations;
using HNControl.Web.Data;
using HNControl.Web.Models;
using HNControl.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace HNControl.Web.Pages.Admin.Employees.Deductions;

public class EditModel : PageModel
{
    public enum SingleApplyOption
    {
        Current = 1,
        Next = 2
    }

    private readonly ApplicationDbContext _db;

    public EditModel(ApplicationDbContext db)
    {
        _db = db;
    }

    [BindProperty(SupportsGet = true)]
    public string? UserId { get; set; }

    [BindProperty(SupportsGet = true)]
    public Guid Id { get; set; }

    public EmployeeProfile? Employee { get; private set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public async Task<IActionResult> OnGetAsync()
    {
        if (string.IsNullOrWhiteSpace(UserId) || Id == Guid.Empty)
            return RedirectToPage("Index");

        Employee = await _db.EmployeeProfiles.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == UserId);
        if (Employee == null) return NotFound();

        var d = await _db.EmployeeDeductions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == Id && x.UserId == UserId);
        if (d == null) return NotFound();

        Input = new InputModel
        {
            Concept = d.Concept,
            Direction = d.Direction,
            Type = d.Type,
            Mode = d.Mode,
            Frequency = d.Frequency,
            ApplyOnHalf = d.ApplyOnHalf,
            TermCount = d.TermCount,
            AutomaticInstallments = d.AutomaticInstallments,
            Amount = d.Amount,
            RatePercent = Math.Round(d.Rate * 100m, 2),
            StartDate = d.StartDate,
            EndDate = d.EndDate,
            SingleApplyIn = ResolveSingleApplyOption(d.StartDate.Date, AppTime.Today),
            TotalAmount = d.TotalAmount,
            RemainingAmount = d.RemainingAmount,
            IsActive = d.IsActive
        };

        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (string.IsNullOrWhiteSpace(UserId) || Id == Guid.Empty)
            return RedirectToPage("Index");

        Employee = await _db.EmployeeProfiles.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == UserId);
        if (Employee == null) return NotFound();

        if (!ModelState.IsValid) return Page();

        var d = await _db.EmployeeDeductions.FirstOrDefaultAsync(x => x.Id == Id && x.UserId == UserId);
        if (d == null) return NotFound();

        var now = DateTime.UtcNow;
        if (Input.Type == EmployeeDeductionType.ComisionVenta)
            Input.Direction = EmployeeDeductionDirection.Bonus;

        var start = Input.StartDate ?? now.Date;
        var freq = Input.Frequency;
        var applyHalf = freq == EmployeeDeductionFrequency.Monthly
            ? (Input.ApplyOnHalf ?? EmployeeDeductionApplyOnHalf.First)
            : (EmployeeDeductionApplyOnHalf?)null;
        var oneShotDeduct = Input.Direction == EmployeeDeductionDirection.Deduct && IsSinglePaymentType(Input.Type);

        // Bono: aplicacion unica en quincena actual.
        if (Input.Direction == EmployeeDeductionDirection.Bonus)
        {
            var (bonusStart, bonusEnd) = ResolveCurrentPeriod(AppTime.Today);
            start = bonusStart;
            Input.StartDate = bonusStart;
            Input.EndDate = bonusEnd;
            Input.Mode = EmployeeDeductionMode.FixedAmount;
            freq = EmployeeDeductionFrequency.Biweekly;
            applyHalf = null;
            Input.TermCount = null;
        }
        else if (oneShotDeduct)
        {
            var (oneStart, oneEnd) = ResolveSelectedPeriod(AppTime.Today, Input.SingleApplyIn);
            start = oneStart;
            Input.StartDate = oneStart;
            Input.EndDate = oneEnd;
            freq = EmployeeDeductionFrequency.Biweekly;
            applyHalf = null;
            Input.TermCount = null;
        }

        var isLoan = Input.Type == EmployeeDeductionType.Prestamo;
        var usePlan = isLoan && Input.Direction == EmployeeDeductionDirection.Deduct && Input.AutomaticInstallments;
        var plan = usePlan ? PayrollLoanPlan.Create(Input.TotalAmount, Input.TermCount, Input.StartDate, freq, applyHalf) : null;
        if (usePlan && plan is null)
        {
            ModelState.AddModelError("", "Para calcular el préstamo indica el inicio, de 1 a 1200 pagos y un total con centavos suficiente para cubrirlos.");
            return Page();
        }
        if (plan is not null)
        {
            start = plan.StartDate;
            Input.Mode = EmployeeDeductionMode.FixedAmount;
        }
        var termCount = isLoan ? Input.TermCount : null;

        DateTime? end = null;
        if (plan is not null)
            end = plan.EndDate;
        else if (termCount.HasValue && termCount.Value > 0)
            end = CalcEndDate(start, freq, applyHalf, termCount.Value);
        else
            end = Input.EndDate;

        var rate = 0m;
        if (Input.Mode is EmployeeDeductionMode.PercentOfBase or EmployeeDeductionMode.PercentOfEstimatedPay)
        {
            rate = Math.Round(Input.RatePercent / 100m, 5);
            if (rate < 0m) rate = 0m;
            if (rate > 1m) rate = 1m;
        }

        // Limpiar valores que no aplican
        var amount = plan?.AmountAt(0) ?? (Input.Mode == EmployeeDeductionMode.FixedAmount ? Input.Amount : 0m);
        if (Input.Mode == EmployeeDeductionMode.FixedAmount) rate = 0m;

        decimal? totalAmount = isLoan ? Input.TotalAmount : null;
        decimal? remainingAmount = plan?.Total ?? (isLoan ? Input.RemainingAmount : null);

        if (isLoan && totalAmount.HasValue && !remainingAmount.HasValue)
            remainingAmount = totalAmount;

        var planChanged = d.AutomaticInstallments != (plan is not null)
            || d.StartDate.Date != start.Date || d.Frequency != freq || d.ApplyOnHalf != applyHalf
            || d.TermCount != termCount || d.TotalAmount != totalAmount;
        if ((d.AutomaticInstallments || plan is not null) && planChanged)
        {
            if (await _db.EmployeeDeductionApplications.AnyAsync(x => x.DeductionId == d.Id))
            {
                ModelState.AddModelError("", "Este préstamo ya tiene abonos registrados. Puedes cambiar el concepto o detenerlo desde Ajustes de nómina.");
                return Page();
            }
            if (plan is not null && await plan.IncludesConfirmedPayrollAsync(_db, UserId))
            {
                ModelState.AddModelError("Input.StartDate", "El plan incluye una quincena ya pagada. Elige una fecha de inicio posterior.");
                return Page();
            }
        }

        d.Concept = Input.Concept.Trim();
        d.Direction = Input.Direction;
        d.Type = Input.Type;
        d.Mode = Input.Mode;
        d.AutomaticInstallments = plan is not null;
        d.Frequency = freq;
        d.ApplyOnHalf = applyHalf;
        d.TermCount = termCount;
        d.Amount = amount;
        d.Rate = rate;
        d.StartDate = start;
        d.EndDate = end;
        d.TotalAmount = totalAmount;
        d.RemainingAmount = remainingAmount;
        d.IsActive = Input.IsActive;
        d.UpdatedAt = now;

        await _db.SaveChangesAsync();

        return RedirectToPage("Index", new { UserId });
    }

    public class InputModel
    {
        [Required, MaxLength(200)]
        public string Concept { get; set; } = "";

        public EmployeeDeductionDirection Direction { get; set; } = EmployeeDeductionDirection.Deduct;

        public EmployeeDeductionType Type { get; set; } = EmployeeDeductionType.Otro;
        public EmployeeDeductionMode Mode { get; set; } = EmployeeDeductionMode.FixedAmount;

        public EmployeeDeductionFrequency Frequency { get; set; } = EmployeeDeductionFrequency.Biweekly;
        public EmployeeDeductionApplyOnHalf? ApplyOnHalf { get; set; } = null;

        [Range(1, 1200)]
        public int? TermCount { get; set; } = null;

        public bool AutomaticInstallments { get; set; }

        [Range(0, 99999999)]
        public decimal Amount { get; set; } = 0m;

        [Range(0, 100)]
        public decimal RatePercent { get; set; } = 0m;

        public DateTime? StartDate { get; set; } = AppTime.Today;
        public DateTime? EndDate { get; set; } = null;
        public SingleApplyOption SingleApplyIn { get; set; } = SingleApplyOption.Current;

        public decimal? TotalAmount { get; set; } = null;
        public decimal? RemainingAmount { get; set; } = null;

        public bool IsActive { get; set; } = true;
    }

    private static DateTime CalcEndDate(DateTime start, EmployeeDeductionFrequency freq, EmployeeDeductionApplyOnHalf? applyHalf, int termCount)
    {
        if (termCount <= 0) return start;

        if (freq == EmployeeDeductionFrequency.Monthly)
        {
            var half = applyHalf ?? EmployeeDeductionApplyOnHalf.First;
            var y = start.Year;
            var m = start.Month;
            DateTime end = start;

            for (var i = 1; i <= termCount; i++)
            {
                end = half == EmployeeDeductionApplyOnHalf.First
                    ? new DateTime(y, m, 15)
                    : new DateTime(y, m, DateTime.DaysInMonth(y, m));

                if (i == termCount) break;

                m++;
                if (m == 13) { m = 1; y++; }
            }

            return end;
        }
        else
        {
            var half = start.Day <= 15 ? 1 : 2;
            var y = start.Year;
            var m = start.Month;
            DateTime end = start;

            for (var i = 1; i <= termCount; i++)
            {
                end = half == 1
                    ? new DateTime(y, m, 15)
                    : new DateTime(y, m, DateTime.DaysInMonth(y, m));

                if (i == termCount) break;

                if (half == 1)
                {
                    half = 2;
                }
                else
                {
                    half = 1;
                    m++;
                    if (m == 13) { m = 1; y++; }
                }
            }

            return end;
        }
    }

    private static (DateTime Start, DateTime End) ResolveCurrentPeriod(DateTime date)
    {
        if (date.Day <= 15)
            return (new DateTime(date.Year, date.Month, 1), new DateTime(date.Year, date.Month, 15));

        return (new DateTime(date.Year, date.Month, 16),
            new DateTime(date.Year, date.Month, DateTime.DaysInMonth(date.Year, date.Month)));
    }

    private static (DateTime Start, DateTime End) ResolveSelectedPeriod(DateTime now, SingleApplyOption option)
    {
        var (start, end) = ResolveCurrentPeriod(now);
        if (option == SingleApplyOption.Next)
        {
            var nextAnchor = end.AddDays(1);
            return ResolveCurrentPeriod(nextAnchor);
        }
        return (start, end);
    }

    private static SingleApplyOption ResolveSingleApplyOption(DateTime startDate, DateTime now)
    {
        var (_, currentEnd) = ResolveCurrentPeriod(now);
        return startDate > currentEnd ? SingleApplyOption.Next : SingleApplyOption.Current;
    }

    private static bool IsSinglePaymentType(EmployeeDeductionType type) =>
        type is EmployeeDeductionType.PensionAlimenticia
            or EmployeeDeductionType.PrimaVacacional
            or EmployeeDeductionType.DiferenciaViaticos
            or EmployeeDeductionType.Otro;
}
