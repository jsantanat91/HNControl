(function () {
    const form = document.querySelector('[data-estimate-form]');
    if (!form) return;

    const lines = form.querySelector('[data-estimate-lines]');
    const customer = form.querySelector('[data-estimate-customer]');
    const output = form.querySelector('[data-estimate-subtotal]');
    const add = form.querySelector('[data-estimate-add]');

    function update() {
        const rows = [...lines.querySelectorAll('[data-estimate-line]')];
        const currency = customer.selectedOptions[0]?.dataset.currency;
        let subtotal = 0;
        for (const [index, row] of rows.entries()) {
            for (const field of row.querySelectorAll('input, textarea, label')) {
                for (const attribute of ['name', 'id', 'for']) {
                    const value = field.getAttribute(attribute);
                    if (value) field.setAttribute(attribute, value
                        .replace(/Lines\[\d+\]/, `Lines[${index}]`)
                        .replace(/Lines_\d+__/, `Lines_${index}__`));
                }
            }
            subtotal += (row.querySelector('[data-estimate-quantity]').valueAsNumber || 0)
                * (row.querySelector('[data-estimate-rate]').valueAsNumber || 0);
            row.querySelector('[data-estimate-remove]').disabled = rows.length < 2;
        }
        add.disabled = rows.length >= 30;
        const options = /^[A-Z]{3}$/.test(currency ?? '')
            ? { style: 'currency', currency }
            : { minimumFractionDigits: 2, maximumFractionDigits: 2 };
        output.textContent = new Intl.NumberFormat('es-MX', options).format(subtotal);
    }

    add.addEventListener('click', () => {
        const row = lines.firstElementChild.cloneNode(true);
        for (const field of row.querySelectorAll('input, textarea')) field.value = '';
        row.querySelector('details').open = false;
        row.querySelector('[data-estimate-quantity]').value = 1;
        row.querySelector('[data-estimate-rate]').value = 0;
        lines.append(row);
        update();
        row.querySelector('input').focus();
    });
    lines.addEventListener('click', event => {
        const remove = event.target.closest('[data-estimate-remove]');
        if (remove && lines.children.length > 1) {
            remove.closest('[data-estimate-line]').remove();
            update();
        }
    });
    lines.addEventListener('input', update);
    customer.addEventListener('change', update);
    update();
})();
