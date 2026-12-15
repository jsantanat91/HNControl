(() => {
    const generate = document.getElementById('generateEmployeePassword');
    if (generate) {
        const password = document.getElementById('Input_Password');
        const status = document.getElementById('employeePasswordStatus');
        const groups = ['ABCDEFGHJKLMNPQRSTUVWXYZ', 'abcdefghijkmnopqrstuvwxyz', '23456789', '!@#$%&*-+=?'];
        const all = groups.join('');
        const random = new Uint32Array(1);
        const indexBelow = length => {
            const limit = Math.floor(0x100000000 / length) * length;
            do { crypto.getRandomValues(random); } while (random[0] >= limit);
            return random[0] % length;
        };

        generate.addEventListener('click', () => {
            const chars = groups.map(group => group[indexBelow(group.length)]);
            while (chars.length < 18) chars.push(all[indexBelow(all.length)]);
            for (let i = chars.length - 1; i > 0; i--) {
                const j = indexBelow(i + 1);
                [chars[i], chars[j]] = [chars[j], chars[i]];
            }
            password.value = chars.join('');
            password.dispatchEvent(new Event('input', { bubbles: true }));
            status.textContent = 'Contraseña generada. Podrás copiarla al crear el empleado.';
        });
    }

    const modal = document.getElementById('employeeAccessModal');
    if (!modal) return;
    const email = document.getElementById('employeeAccessEmail');
    const password = document.getElementById('employeeAccessPassword');
    const status = document.getElementById('employeeCopyStatus');
    const show = document.getElementById('showEmployeeAccessPassword');
    const forget = () => {
        password.value = '';
        password.removeAttribute('value');
        modal.remove();
    };
    window.addEventListener('pagehide', forget, { once: true });
    modal.addEventListener('hidden.bs.modal', forget, { once: true });

    show.addEventListener('click', () => {
        const visible = password.type === 'password';
        password.type = visible ? 'text' : 'password';
        show.setAttribute('aria-pressed', String(visible));
        show.textContent = visible ? 'Ocultar' : 'Mostrar';
    });

    modal.querySelectorAll('[data-copy-employee-access]').forEach(button => {
        button.addEventListener('click', async () => {
            const which = button.dataset.copyEmployeeAccess;
            const value = which === 'both' ? 'Correo: ' + email.value + '\nContraseña: ' + password.value
                : (which === 'email' ? email.value : password.value);
            try {
                await navigator.clipboard.writeText(value);
                status.textContent = 'Copiado al portapapeles.';
            } catch {
                status.textContent = 'El navegador no permitió copiar. Puedes seleccionar el correo y mostrar la contraseña para copiarlos manualmente.';
            }
        });
    });
    bootstrap.Modal.getOrCreateInstance(modal).show();
})();
