# Alta de cliente y proyecto integral

El levantamiento web sigue llegando a `/Ventas/Factibilidad`. El dictamen viable y el cliente activo habilitan Propuestas de solución. Un dictamen no viable se conserva con sus comentarios y envío. Al reabrirlo se captura el motivo y queda disponible el historial. Las órdenes y los proyectos anteriores siguen ligados a sus expedientes originales.

## Propuesta y contrato

1. Prepara y envía la estimación en Zoho Books. En Control, vincula su ID desde la factibilidad viable. Control lee número, cliente, estado y PDF usando la API oficial. Usa **Sincronizar** para actualizar el estado.
2. Confirma que la estimación y su cliente sean correctos. Con la estimación enviada o aceptada en Zoho, solicita firma desde Control. El contacto principal recibe su enlace. El PDF que revisó queda fijado con su SHA-256. Si hay un cambio antes de la firma de HN, archiva esa revisión y vincula la nueva.
3. El cliente firma primero y HN contrafirma en Control. El PDF con ambas firmas queda descargable. El correo final incluye las copias configuradas y se puede reintentar en caso de fallo de SMTP.
4. **Preparar contrato** abre el alta actual con los datos verificables del cliente y del requerimiento. Completa los campos del contrato y genera el Contrato/NDA en Documentos. Control habilita **Crear proyecto** al comprobar las dos firmas y el PDF final del contrato.

La conexión de Zoho usa permisos de lectura. La guía [Zoho Books y propuestas](zoho-books-propuestas.md) indica cómo generar las credenciales en Zoho y configurarlas en Control.

## Proyecto y Go Live

El expediente incluye objetivo, alcance, acta imprimible, interesados, hitos, órdenes y bitácora. Los contratos y las órdenes siguen usando sus módulos actuales. En el nuevo flujo, prepara la orden desde el expediente para conservar los vínculos con cliente, contrato y proyecto.

Go Live exige una orden finalizada y firmada o una referencia histórica con evidencia, y confirmación del envío de la orden, bienvenida, facturación, inventario y monitoreo. El equipo confirma estas tareas y guarda la evidencia antes de cerrar. El alta de inventario, el envío de bienvenida y la facturación se realizan desde los sistemas responsables.

OpenProject y Nextcloud se alojan dentro del stack `hncontrol`. En **Plan de trabajo** puedes crear o vincular un espacio privado y editar tareas, responsables, fechas, estado y avance desde Control. Las opciones disponibles dependen del flujo y los integrantes definidos en OpenProject. En **Documentos** puedes crear carpetas, subir archivos de hasta 25 MB y descargarlos usando los permisos de Control. El acta, los hitos y Go Live siguen registrados en el expediente de Control.

## Actualización de Control

Los cambios de esquema son aditivos y se ejecutan al iniciar. Si el usuario de la app no tiene permisos de DDL, aplica los scripts `20261204_solution_proposals.sql`, `20261204_solution_proposals_signing.sql`, `20261204_project_workspaces.sql` y `20261204_zoho_books_connections.sql` con el usuario propietario antes de sustituir el contenedor.

Conserva los volúmenes de documentos y Data Protection de HN Control. Carga el archivo adicional de Compose y preserva los volúmenes propios de cada servicio y sus credenciales. La cuenta de OpenProject puede crear espacios privados y opera únicamente en los espacios en los que tiene permiso. Consulta la [guía del stack](../deploy/project-tools/README.md).
