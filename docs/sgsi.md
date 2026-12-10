# Documentos internos y SGSI en HN Control

Para la certificación, Dirección aprueba el alcance y los responsables. El punto de partida propuesto es la operación y el soporte de servicios de conectividad y plataformas web administradas por HN. El SGSI registra lo que la empresa decide, aplica y verifica. [ISO/IEC 27001:2022](https://www.iso.org/standard/27001)

## Fase 1. Biblioteca interna y registro base

1. En Portainer, ejecuta una vez la tarea **nc-provision** del perfil **project-setup** del stack existente. Prepara el usuario **hn_control_library**, comprueba su acceso WebDAV y guarda su token en el volumen privado que ya monta Control. El token de expedientes se conserva. Si usas un Nextcloud separado sin ese perfil, suministra **HN_INTERNAL_DOCUMENTS_NEXTCLOUD_URL**, **HN_INTERNAL_DOCUMENTS_NEXTCLOUD_USER** y **HN_INTERNAL_DOCUMENTS_NEXTCLOUD_PASSWORD** mediante la configuración privada del stack. [Guía del stack](../deploy/project-tools/README.md)
2. Despliega HN Control Web. Los scripts aditivos de la carpeta **HNControl.Web/Sql** se ejecutan al arrancar. Si la cuenta de la base carece de permiso DDL, aplica **20261210_internal_documents.sql**, **20261210_sgsi_registry.sql**, **20261210_sgsi_operations.sql**, **20261210_sgsi_audit.sql** y **20261210_employee_records.sql**, en ese orden, dentro de una transacción con el propietario de la base.
3. En **Sistema → Seguridad**, concede el módulo **Documentos internos** y los permisos de las áreas que correspondan. El módulo permite leer documentos publicados de **General**. Operaciones/NOC, RH y Finanzas requieren permiso de su biblioteca. Asigna edición y aprobación por separado. Otorga **Seguridad y cumplimiento** y sus acciones a quienes gestionan o consultan el SGSI.
4. Carga el reglamento y las políticas aprobadas por HN. A cada documento asigna propietario, fecha de revisión, área y tipo. Envía la revisión a aprobación y publica la versión correspondiente. Valida los permisos de un rol básico y de las áreas restringidas. Vincula la evidencia de un control a una revisión publicada concreta.
5. En **Seguridad y cumplimiento**, documenta el alcance validado, activos y proveedores pertinentes. Relaciona los riesgos con sus controles y registra responsable, tratamiento y aceptación del riesgo residual. En la Declaración de Aplicabilidad registra los controles necesarios, su justificación, implementación y las exclusiones justificadas del Anexo A. [Nota de ISO sobre la Declaración de Aplicabilidad](https://committee.iso.org/files/live/sites/tc1sc27/files/resources/ISO-IECJTC1-SC27-WG1_N3298_Auditing%20Practices%20Note%20-%20SoA.pdf)

### Expedientes de empleados

En **Empleados → Ver ficha → Expediente** se puede cargar o cambiar la foto. El checklist incluye INE, comprobante de domicilio, constancia de situación fiscal y comprobante del NSS. La CURP, el contrato laboral firmado y otros documentos pueden incorporarse cuando correspondan. [SAT](https://sat.gob.mx/portal/public/tramites/constancia-de-situacion-fiscal) · [IMSS](https://www.imss.gob.mx/tramites/imss02008) · [CURP](https://www.gob.mx/curp/)

En **Sistema → Seguridad**, concede el módulo **Expedientes de empleados** y las acciones de consulta, edición o retiro a los roles de RH correspondientes. El módulo tiene su propio directorio, con consulta de bajas. La bitácora del expediente registra la carga, reemplazo, verificación, retiro y descarga.

Ejecuta una vez el **nc-provision** actualizado para crear **hn_control_hr_records** y comprobar WebDAV. En una instalación externa, la cuenta independiente se configura con **HN_EMPLOYEE_RECORDS_NEXTCLOUD_URL**, **HN_EMPLOYEE_RECORDS_NEXTCLOUD_USER** y **HN_EMPLOYEE_RECORDS_NEXTCLOUD_PASSWORD**. El servicio conserva la foto en el almacenamiento de perfiles y los documentos en la cuenta privada de expedientes. Incluye ambos orígenes en los respaldos.

## Fase 2. Operación y evidencias

Activa **HN_SGSI_PHASE2_ENABLED=true** y redespliega HN Control Web. Concede las acciones de lectura, gestión, aprobación y auditoría según funciones. La acción de incidentes restringidos da acceso al expediente de seguridad. El ticket de Support sigue administrándose en Support.

- En **Operación del SGSI**, registra incidentes, cambios de producción, revisiones de acceso y bajas, ejercicios de recuperación, auditorías, revisiones por Dirección y acciones correctivas.
- En una baja, HN Control revoca sus propias sesiones. Documenta en el expediente el retiro verificado de accesos personales en Support, Nextcloud y OpenProject, y la rotación de llaves que esa persona administraba. Esas cuentas se verifican en cada sistema.
- Con la fase 2 activa, concede **Inventario de servicios · copiar credenciales** a los roles autorizados de la APK. La capacidad se verifica en la API. La primera actualización invalida los tokens móviles anteriores al cambio de firma. El personal vuelve a entrar con su contraseña.
- **Bitácora de seguridad** muestra los eventos instrumentados de Control. Configura el colector externo para conservar, con acceso restringido, los eventos estructurados **SGSI** del contenedor y los eventos propios de los demás servicios. A partir de esos registros alerta por fallos de respaldo y cambios privilegiados según la política de HN.

### Respaldo externo y ensayo de recuperación

Usa un host de respaldos con acceso de sólo lectura a los orígenes de datos y a un repositorio restic fuera del servidor principal. Mantén sus credenciales, la contraseña del repositorio y los servicios de conexión de PostgreSQL en archivos privados gestionados por operación. Configura cada entrada de servicio PostgreSQL en **PGSERVICEFILE** y sus contraseñas en **PGPASSFILE**. Separa las credenciales de restauración de las del trabajo programado. [Restic](https://restic.readthedocs.io/en/stable/040_backup.html)

- **Control** comprende la base, archivos de aplicación, llaves de Data Protection y configuración privada que permita recrear el servicio.
- **Support** comprende la base, archivos persistentes y configuración privada.
- **Nextcloud** comprende la base y los datos, configuración y aplicaciones de Nextcloud. **OpenProject** comprende la base, adjuntos y parámetros privados.

Ejecuta `bash deploy/sgsi/backup.sh <sistema> <servicio-pg> <ruta-absoluta> [más-rutas]` para cada sistema. Suministra las rutas reales de los volúmenes o de snapshots montados. Para que datos y base correspondan, toma los snapshots durante una ventana coordinada en que el servicio y sus procesos de escritura estén en pausa. El script identifica ambos respaldos con la misma etiqueta de ejecución e informa finalización cuando ambas operaciones terminan correctamente. Programa el comando según los objetivos de recuperación de HN y registra cualquier fallo del trabajo programado. [Respaldo de Nextcloud](https://docs.nextcloud.com/server/stable/admin_manual/maintenance/backup.html)

Para ensayar, recupera una pareja verificada de snapshots en un entorno aislado que use servicios y credenciales diferentes. Comprueba que abren las aplicaciones, los archivos asociados y las versiones. Mide el tiempo real de recuperación y la antigüedad de los datos recuperados. Registra el resultado con evidencia en **Continuidad**. La interfaz web de Control ofrece la descarga auditada del SQL de su base. La restauración se realiza mediante el procedimiento de infraestructura aprobado.
