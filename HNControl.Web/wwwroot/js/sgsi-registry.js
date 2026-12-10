(() => {
    "use strict";

    function showFieldsWhen(sourceSelector, fieldsSelector, visibleChoice) {
        const source = document.querySelector(sourceSelector);
        if (!source) return;
        const fields = source.closest("form").querySelectorAll(fieldsSelector);
        const update = () => {
            const visible = source.value === visibleChoice;
            for (const field of fields) {
                field.hidden = !visible;
                for (const input of field.querySelectorAll("select, input, textarea"))
                    input.disabled = !visible;
            }
        };
        source.addEventListener("change", update);
        update();
    }

    showFieldsWhen("[data-sgsi-inventory-kind]", "[data-sgsi-provider]", "1");
    showFieldsWhen("[data-sgsi-applicability]", "[data-sgsi-implementation]", "1");
})();
