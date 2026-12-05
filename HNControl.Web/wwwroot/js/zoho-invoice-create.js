(() => {
    const form = document.querySelector('[data-invoice-draft]');
    if (!form) return;

    const lines = form.querySelector('[data-invoice-lines]');
    const add = form.querySelector('[data-add-invoice-line]');
    const save = form.querySelector('[data-save-invoice]');
    const maxLines = 25;

    function updateLines() {
        const rows = [...lines.querySelectorAll('[data-invoice-line]')];
        rows.forEach((row, index) => {
            row.querySelector('[data-line-heading]').textContent = `Concepto ${index + 1}`;
            row.querySelectorAll('[data-line-input]').forEach(input => {
                const field = input.dataset.lineInput;
                input.name = `Draft.Lines[${index}].${field}`;
                input.id = `Draft_Lines_${index}__${field}`;
                row.querySelector(`[data-line-label="${field}"]`).htmlFor = input.id;
            });
            const remove = row.querySelector('[data-remove-invoice-line]');
            if (remove) remove.disabled = rows.length === 1;
        });
        if (add) add.disabled = rows.length >= maxLines;
    }

    if (add) {
        add.addEventListener('click', () => {
            if (lines.children.length >= maxLines) return;
            const row = lines.firstElementChild.cloneNode(true);
            row.querySelectorAll('[data-line-input]').forEach(input => {
                input.value = input.dataset.lineInput === 'Quantity' ? '1' : '';
            });
            lines.append(row);
            updateLines();
            row.querySelector('[data-line-input]').focus();
        });
        lines.addEventListener('click', event => {
            const button = event.target.closest('[data-remove-invoice-line]');
            if (!button || lines.children.length <= 1) return;
            button.closest('[data-invoice-line]').remove();
            updateLines();
            add.focus();
        });
        lines.addEventListener('change', event => {
            const select = event.target;
            if (select.dataset.lineInput !== 'ItemId' || !select.value) return;
            const row = select.closest('[data-invoice-line]');
            const item = select.selectedOptions[0].dataset;
            const fields = {
                Name: item.itemName,
                Rate: item.itemRate,
                SatProductCode: item.itemProduct,
                SatUnitCode: item.itemUnit,
                TaxId: item.itemTax
            };
            Object.entries(fields).forEach(([field, value]) => {
                row.querySelector(`[data-line-input="${field}"]`).value = value ?? '';
            });
        });
    }
    updateLines();
    form.addEventListener('submit', () => { save.disabled = true; });
    window.addEventListener('pageshow', () => { save.disabled = false; });
})();
