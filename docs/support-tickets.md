# Tickets de HN Support en Clientes

La pestaña **Soporte** carga los tickets del cliente al abrirla. Puedes filtrar, leer la conversación visible y abrir el ticket original en Support. Los usuarios con acceso a la ficha pueden ver los tickets. Para crearlos se requiere permiso de edición del cliente y un contacto con correo en el directorio sincronizado.

Support asigna el folio y envía su acuse desde los canales ya configurados. Si la respuesta de alta se pierde, reenvía el mismo formulario para consultar la solicitud con su identificador original. Support recupera el folio sin repetir el alta.

## Activación

1. Despliega **HN Support 2.10.3** primero, incluido el servicio `hn_support_directory`. La aplicación prepara el esquema al iniciar y el directorio se actualiza en su siguiente ciclo.
2. Despliega **HN Control 2.6.16**. Si la conexión actual de Support ya usa la clave compartida, Control puede reutilizarla. Para separar el permiso de estos endpoints, configura el mismo valor para `HN_CONTROL_TICKETS_KEY` en Support y `HN_SUPPORT_TICKETS_KEY` en Control. La URL por defecto es `https://support.hubnet-solutions.net` y puede configurarse con `HN_SUPPORT_TICKETS_BASE_URL`.
3. En la ficha de un cliente sincronizado abre **Soporte** y consulta un folio histórico conocido. En **Contactos**, pulsa **Sincronizar desde Support** para agregar sus contactos verificados.

## Contactos y folios históricos

El historial incluye tickets con empresa asignada y folios antiguos que Support puede atribuir mediante un contacto con vínculo verificable. Si la empresa de esos folios proviene de un directorio anterior, vincúlala en Support a la ficha vigente de Control. La asociación se verifica con el código de cliente o el RFC. Los folios con datos contradictorios requieren revisar su asignación en Support.

La importación se solicita por empresa desde **Contactos** con permiso de edición. Agrega cuentas activas y verificadas de esa empresa, deduplica por correo y respeta el contacto principal de la ficha. Para usar un contacto recién agregado al abrir un ticket, deja que el directorio de Support reciba el siguiente ciclo de sincronización.

Los dominios, HTTPS y la negociación poscuántica se verifican en el borde de Cloudflare. Consulta [la guía de configuración y comprobación](https://github.com/jsantanat91/HN-Support/blob/main/docs/cloudflare-pqc.md).
