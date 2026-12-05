# Alta de cliente y proyecto integral

El levantamiento web sigue llegando a `/Ventas/Factibilidad`. El dictamen viable y el cliente activo habilitan Propuestas de solución. Un dictamen no viable se conserva con sus comentarios y envío. Al reabrirlo se captura el motivo y queda disponible el historial. Las órdenes y los proyectos anteriores siguen ligados a sus expedientes originales.

## Propuesta y contrato

1. Desde la factibilidad viable abre **Crear estimación** o usa **Propuestas → Nueva estimación**. Elige el cliente de Zoho, captura los conceptos y confirma los destinatarios. Control registra el borrador, el folio y el PDF. Revisa el PDF y usa **Enviar por Zoho Books**. Si ya existe una estimación en Zoho puedes vincularla por ID. Usa **Sincronizar** para actualizar el estado.
2. Confirma que la estimación y su cliente sean correctos. Con la estimación enviada o aceptada en Zoho, solicita firma desde Control. El contacto principal recibe su enlace. El PDF que revisó queda fijado con su SHA-256. Si hay un cambio antes de la firma de HN, archiva esa revisión y vincula la nueva.
3. El cliente firma primero y HN contrafirma en Control. El PDF con ambas firmas queda descargable. El correo final incluye las copias configuradas y se puede reintentar en caso de fallo de SMTP.
4. **Preparar contrato** abre el alta actual con los datos verificables del cliente y del requerimiento. Completa los campos del contrato y genera el Contrato/NDA en Documentos. Control habilita **Crear proyecto** al comprobar las dos firmas y el PDF final del contrato.

La conexión de Zoho autoriza la consulta de clientes, la creación, el envío y la lectura de estimaciones y la consulta de facturas. La guía [Zoho Books y propuestas](zoho-books-propuestas.md) indica cómo generar las credenciales en Zoho y configurarlas en Control.

## Proyecto y Go Live

El expediente incluye objetivo, alcance, actas en PDF, interesados, hitos, órdenes y bitácora. Prepara la orden desde el expediente para conservar los vínculos con cliente, contrato y proyecto.

En **Interesados**, selecciona un contacto del cliente o registra uno nuevo. Control reutiliza el contacto si coinciden su correo y su nombre. El nombre y el correo de cada firmante quedan registrados en la revisión que se emite.

En **Actas y firmas**, elige **Inicio** o **Entrega**. Al emitir, cada interesado y la persona que representa a HN recibe su propia liga para revisar el PDF, aceptar esa revisión y firmar a mano en la pantalla. Cuando todos firman, se habilita el PDF final con las imágenes de las firmas, las fechas y las huellas SHA-256. Puedes enviar la copia final por correo desde la misma sección. Si cambian los datos del acta, emite una nueva revisión. Las revisiones anteriores conservan sus firmas.

Para **Go Live**, verifica una orden finalizada y firmada o registra la evidencia de una orden externa. Guarda la confirmación de envío, bienvenida, facturación, inventario y monitoreo antes de emitir el acta de entrega. El cierre exige la revisión vigente con todas sus firmas.

OpenProject y Nextcloud se alojan dentro del stack `hncontrol`. El alta del proyecto prepara el plan y la carpeta privados. En **Plan de trabajo**, selecciona **Cronograma** para ver el Gantt o **Calendario** para programar desde una fecha. La ficha de cada actividad muestra el historial de OpenProject. Los estados, tipos y responsables disponibles dependen del flujo y los integrantes del plan en OpenProject.

En **Documentos**, usa **Versiones** en la fila de un archivo para descargar una revisión, subir una nueva o recuperar una anterior. Los archivos se pueden subir con un tamaño de hasta 25 MB. Nextcloud aplica la política de retención del servidor. Las actas emitidas conservan sus revisiones en el expediente de Control.

### Seguimiento

- En **Plan de trabajo**, vincula predecesoras y captura la espera en días hábiles. OpenProject aplica el calendario y el modo de programación del paquete. En el **Cronograma**, aprueba una línea base con motivo y selecciona una revisión para comparar fechas. Registra el inicio y fin reales cuando se conozcan. Control guarda cada corrección como revisión y muestra el desfase respecto a la línea base. [Dependencias y programación de OpenProject](https://www.openproject.org/docs/user-guide/gantt-chart/scheduling/)
- En Portainer, `HN_PROJECT_SIGNATURE_REMINDERS=true` habilita los recordatorios para firmantes que ya recibieron una liga válida. El correo dirige al firmante a su invitación original.
- `HN_PROJECT_MILESTONE_REMINDERS=true` habilita los avisos de hitos al responsable activo. `HN_PROJECT_OPENPROJECT_MILESTONE_REMINDERS=true` incluye los hitos abiertos del plan vinculado. Para empezar por un grupo de expedientes usa `HN_PROJECT_REMINDER_PROJECT_IDS` con los UUID separados por comas. Los correos se procesan en días hábiles y horario de Ciudad de México.

## Actualización de Control

Los cambios de esquema se ejecutan al iniciar. Si el usuario de la app no tiene permisos de DDL, aplica los scripts de `HNControl.Web/Sql` en el orden definido en `HNControl.Web/Services/OnboardingSchema.cs` con el usuario propietario. La versión de actas agrega `20261205_project_handovers.sql`. Las ligas utilizan la URL pública configurada para los demás documentos de HN Control.

Conserva los volúmenes de documentos y Data Protection de HN Control. Carga el archivo adicional de Compose y preserva los volúmenes propios de cada servicio y sus credenciales. La cuenta de OpenProject puede crear espacios privados y opera únicamente en los espacios en los que tiene permiso. Consulta la [guía del stack](../deploy/project-tools/README.md).
