(() => {
    const byId = id => document.getElementById(id);
    const field = name => byId('Input_' + name);
    const mode = field('Mode'), type = field('Type'), direction = field('Direction');
    const frequency = field('Frequency'), half = field('ApplyOnHalf'), start = field('StartDate');
    const term = field('TermCount'), total = field('TotalAmount'), auto = field('AutomaticInstallments');
    const dateFormat = new Intl.DateTimeFormat('es-MX', { timeZone: 'UTC' });
    const money = new Intl.NumberFormat('es-MX', { style: 'currency', currency: 'MXN' });
    const schedule = byId('loanSchedule');
    const summary = byId('loanScheduleSummary');
    const rows = byId('loanScheduleRows');
    const endPreview = byId('endPreview');

    function section(id, visible) {
        const element = byId(id);
        element.classList.toggle('d-none', !visible);
        element.querySelectorAll('input, select, textarea').forEach(control => control.disabled = !visible);
    }

    function payrollDate(year, month, secondHalf) {
        const date = new Date(0);
        date.setUTCFullYear(year, month + (secondHalf ? 1 : 0), secondHalf ? 0 : 15);
        return date;
    }

    function preview(isLoan, automatic, monthly) {
        schedule.hidden = true;
        endPreview.hidden = true;
        const count = term.valueAsNumber;
        if (!isLoan || !Number.isInteger(count) || count < 1 || count > 1200 || !start.valueAsDate) return;

        const [year, selectedMonth, day] = start.value.split('-').map(Number);
        const secondHalf = monthly ? half.value === '2' : day > 15;
        let month = selectedMonth - 1;
        if (automatic && monthly && !secondHalf && day > 15) month++;
        const closingDate = index => {
            const offset = index + (secondHalf ? 1 : 0);
            return monthly ? payrollDate(year, month + index, secondHalf)
                : payrollDate(year, month + Math.floor(offset / 2), offset % 2 === 1);
        };
        const end = closingDate(count - 1);
        if (end.getUTCFullYear() > 9999) return;
        endPreview.hidden = false;
        endPreview.textContent = 'Último cierre programado · ' + dateFormat.format(end);

        const cents = Math.round(total.valueAsNumber * 100);
        if (!automatic || !Number.isFinite(cents) || cents < count
            || total.valueAsNumber > 99999999 || total.validity.stepMismatch) return;

        const base = Math.floor(cents / count);
        const extras = cents % count;
        const fragment = document.createDocumentFragment();
        for (let index = 0; index < count; index++) {
            const row = document.createElement('li');
            row.className = 'list-group-item d-flex align-items-center gap-2';
            const date = document.createElement('span');
            date.textContent = dateFormat.format(closingDate(index));
            const amount = document.createElement('strong');
            amount.className = 'ms-auto';
            amount.textContent = money.format((base + (index < extras ? 1 : 0)) / 100);
            row.append(date, amount);
            fragment.append(row);
        }
        rows.replaceChildren(fragment);
        summary.textContent = count + (count === 1 ? ' pago' : ' pagos') + ' · Total ' + money.format(cents / 100);
        schedule.hidden = false;
    }

    function refresh() {
        if (type.value === '5') direction.value = '2';
        const isBonus = direction.value === '2';
        const single = !isBonus && ['1', '3', '4', '99'].includes(type.value);
        const isLoan = !isBonus && type.value === '2';
        const automatic = isLoan && auto.checked;
        const monthly = !isBonus && !single && frequency.value === '2';
        const percent = !isBonus && !automatic && mode.value !== '1';

        section('wrapAutomaticInstallments', isLoan);
        section('wrapMode', !isBonus && !automatic);
        section('wrapAmount', !automatic && !percent);
        section('wrapRate', percent);
        section('wrapApplyOnHalf', monthly);
        section('wrapFrequency', !isBonus && !single);
        section('wrapSingleApply', single);
        section('wrapLoan', isLoan);
        section('wrapLoanBalance', isLoan && !automatic);
        section('wrapTerm', isLoan);
        section('wrapStartDate', !isBonus && !single);
        section('wrapEndDate', !isBonus && !single && !(isLoan && (automatic || term.valueAsNumber > 0)));
        byId('loanStartHelp').hidden = !isLoan || monthly;
        start.required = term.required = total.required = automatic;
        preview(isLoan, automatic, monthly);
    }

    [mode, type, direction, frequency, half, term, start, total, auto].forEach(control => {
        control.addEventListener('change', refresh);
        control.addEventListener('input', refresh);
    });
    refresh();
})();
