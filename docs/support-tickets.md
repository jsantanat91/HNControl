# Tickets de HN Support en Clientes

La pestaña **Soporte** carga los tickets del cliente al abrirla. Control consulta a HN Support usando el ID del cliente sincronizado. Puedes filtrar, leer la conversación visible y abrir el ticket original en Support. Los usuarios con acceso a la ficha pueden ver los tickets. Para crearlos se requiere permiso de edición del cliente y un contacto con correo en el directorio sincronizado.

Support asigna el folio y envía su acuse desde los canales ya configurados. Si la respuesta de alta se pierde, reenvía el mismo formulario para consultar la solicitud con su identificador original. Support recupera el folio sin repetir el alta.

## Activación

1. Despliega **HN Support 2.10.2** primero. Verifica la sincronización del directorio de clientes y contactos desde HN Control. La asociación usa el ID del cliente y su organización en Support.
2. Despliega **HN Control 2.6.15**. Si la conexión actual de Support ya usa la clave compartida, Control puede reutilizarla. Para separar el permiso de estos endpoints, configura el mismo valor para `HN_CONTROL_TICKETS_KEY` en Support y `HN_SUPPORT_TICKETS_KEY` en Control. La URL por defecto es `https://support.hubnet-solutions.net` y puede configurarse con `HN_SUPPORT_TICKETS_BASE_URL`.
3. En la ficha de un cliente sincronizado abre **Soporte**, consulta un folio conocido y registra un ticket desde un contacto de pruebas. El folio aparece en ambos sistemas.

Los dominios, HTTPS y la negociación poscuántica se verifican en el borde de Cloudflare. Consulta [la guía de configuración y comprobación](https://github.com/jsantanat91/HN-Support/blob/main/docs/cloudflare-pqc.md).
