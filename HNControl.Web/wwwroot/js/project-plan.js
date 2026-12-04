const markdownFile = document.querySelector("[data-plan-markdown]");
const description = document.querySelector("[data-plan-description]");
const importMessage = document.querySelector("[data-plan-import-message]");

markdownFile?.addEventListener("change", async () => {
    const file = markdownFile.files[0];
    if (!file || !description || !importMessage) return;
    if (!/\.(md|markdown)$/i.test(file.name) || file.size > 96000) {
        importMessage.textContent = "Elige un archivo Markdown de hasta 96 KB.";
        markdownFile.value = "";
        return;
    }

    try {
        const markdown = await file.text();
        if (markdown.length > description.maxLength) {
            importMessage.textContent = "El archivo supera el límite de 24,000 caracteres.";
        } else {
            description.value = markdown;
            importMessage.textContent = "Archivo cargado en la descripción. Guarda el paquete para aplicar el cambio.";
        }
    } catch {
        importMessage.textContent = "No se pudo leer el archivo.";
    }
    markdownFile.value = "";
});
