(() => {
    const container = document.getElementById('recurring-lines');
    const addButton = document.getElementById('recurring-add-line');
    if (!container || !addButton) return;

    function refreshLines() {
        const lines = Array.from(container.querySelectorAll('[data-recurring-line]'));
        for (const [index, line] of lines.entries()) {
            line.querySelector('[data-line-title]').textContent = `Concepto ${index + 1}`;
            line.querySelector('[data-remove-recurring-line]').disabled = lines.length === 1;
            for (const field of line.querySelectorAll('[name], [id], [for]')) {
                if (field.id) field.id = field.id.replace(/Lines_\d+__/, `Lines_${index}__`);
                if (field.name) field.name = field.name.replace(/Lines\[\d+\]/, `Lines[${index}]`);
                if (field.htmlFor) field.htmlFor = field.htmlFor.replace(/Lines_\d+__/, `Lines_${index}__`);
            }
        }
        addButton.disabled = lines.length >= 25;
    }

    addButton.addEventListener('click', () => {
        const line = container.querySelector('[data-recurring-line]').cloneNode(true);
        for (const input of line.querySelectorAll('input, select, textarea')) {
            input.value = input.name.endsWith('.Quantity') ? '1' : '';
            input.classList.remove('input-validation-error');
        }
        container.append(line);
        refreshLines();
        line.querySelector('input').focus();
    });

    container.addEventListener('click', event => {
        const button = event.target.closest('[data-remove-recurring-line]');
        if (!button || button.disabled) return;
        button.closest('[data-recurring-line]').remove();
        refreshLines();
        addButton.focus();
    });

    refreshLines();
})();
