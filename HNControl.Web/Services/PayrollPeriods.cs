namespace HNControl.Web.Services;

public static class PayrollPeriods
{
    public static (DateTime First, DateTime Last) EquivalentCloses(DateTime start, DateTime end)
    {
        end = TimeUtil.UtcDate(end);
        // The scheduled mailer historically used the 30th for the same half-month the panel closes on the 31st.
        return start.Day == 16 && start.Year == end.Year && start.Month == end.Month
            && end.Day >= 30 && DateTime.DaysInMonth(end.Year, end.Month) == 31
            ? (end.AddDays(30 - end.Day), end.AddDays(31 - end.Day))
            : (end, end);
    }
}
