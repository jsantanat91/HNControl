# OpenProject y Nextcloud dentro de HN Control

El stack Git `hncontrol` en Portainer Standalone usa `HNControl.Web/docker-compose.yml` y carga `deploy/project-tools/compose.portainer.yaml` en **Additional paths**. El segundo archivo agrega ambos servicios al mismo despliegue. En HN Control, abre un proyecto y usa **Plan de trabajo** para gestionar sus tareas y **Documentos** para usar su carpeta privada.

## Variables de Portainer

Conserva las variables actuales de HN Control. Configura nombres internos canónicos sin esquema en `HN_OPENPROJECT_HOST` y `HN_NEXTCLOUD_HOST`. Los valores `openproject.hn.test` y `nextcloud.hn.test` funcionan para esta instalación exclusivamente interna. Docker resuelve los alias de servicio y la interfaz de Control se mantiene en su dominio habitual.

Genera secretos independientes para `HN_OP_DATABASE_PASSWORD`, `HN_OP_SECRET_KEY_BASE`, `HN_OP_ADMIN_PASSWORD`, `HN_NC_DATABASE_PASSWORD` y `HN_NC_ADMIN_PASSWORD`. Usa hexadecimal para las contraseñas de las bases de datos y 64 bytes aleatorios en hexadecimal para la clave Rails. Guarda estos valores en las variables privadas de Portainer. Puedes definir `HN_OP_ADMIN_EMAIL` y `HN_NC_ADMIN_USER`.

En un Linux con acceso al código y a las variables de Portainer, se puede validar el Compose sin imprimir valores.

```sh
docker compose -f HNControl.Web/docker-compose.yml -f deploy/project-tools/compose.portainer.yaml --env-file /ruta/privada/hncontrol.env config --quiet
```

## Servicios

| Contenedor | Función |
| --- | --- |
| `hncontrol_web` | La interfaz y los permisos de los expedientes. Conserva la base de Control y sus volúmenes originales. |
| `openproject-web` | API de planificación que usa Control. |
| `openproject-worker`, `openproject-cron` | Procesan trabajos en segundo plano y tareas programadas de la misma instalación de OpenProject. |
| `op-db`, `op-cache` | PostgreSQL 18 con pgvector y caché Memcached, exclusivos de OpenProject. |
| `op-seed`, `op-bootstrap` | Tareas de instalación y conexión de OpenProject. Se espera que terminen en código 0. |
| `nextcloud-web` | API WebDAV que usa Control para los archivos. |
| `nextcloud-cron` | Tareas programadas de la misma instalación de Nextcloud. Comparte los datos con `nextcloud-web`. |
| `nc-db`, `nc-cache` | PostgreSQL 17 y Redis, exclusivos de Nextcloud. |
| `nc-provision` | Prepara las cuentas separadas de proyectos, biblioteca interna y expedientes de empleados. Verifica WebDAV y conserva los tokens existentes. Se espera código 0. |

Las dos API se conectan con Control por una red Docker interna. Cada base tiene otra red privada, sin puertos de host. Las cuentas de integración tienen sus propios volúmenes de credenciales. Control los monta en modo lectura. Preserva esos volúmenes y los de las bases y documentos al actualizar. Gestiona cualquier respaldo que los incluya como información sensible.

Para instalar desde cero activa temporalmente `COMPOSE_PROFILES=project-setup` en Portainer. Activa ese mismo perfil al actualizar la versión de OpenProject para ejecutar sus migraciones. Una vez que las tres tareas de instalación terminen correctamente, desactiva el perfil para las actualizaciones normales de HN Control. Se pueden retirar sus contenedores detenidos conservando todos los volúmenes. [Perfiles de Compose](https://docs.docker.com/compose/how-tos/profiles/)

Para habilitar la biblioteca y los expedientes de empleados en un stack instalado, ejecuta la tarea actualizada `nc-provision`. Si dispones de Docker Compose en el host, usa los mismos archivos, nombre de proyecto y variables del stack con `--profile project-setup run --rm nc-provision`. En el log confirma **HTTP 207** para **hn_control_library**, **hn_control_files** y **hn_control_hr_records**. Después abre **Documentos internos** o **Expedientes de empleados** en HN Control. [Guía del SGSI](../../docs/sgsi.md)

## Verificar

1. En Portainer verifica `healthy` para las dos bases y las dos aplicaciones web. Si el perfil de instalación está activo, verifica que sus tareas terminaron en `exited - code 0`.
2. Desde un proyecto de prueba en Control, abre **Plan de trabajo**, crea su espacio privado y registra una tarea. Para vincular un espacio anterior, el usuario de integración debe tener acceso a ese espacio.
3. En **Documentos**, crea una carpeta y carga un archivo de prueba. Abre el archivo desde el mismo expediente. Los documentos nuevos se guardan bajo `HNControl/Projects/{id del proyecto}` en la cuenta de integración.
4. Si se retira una credencial manualmente, restaura la credencial correspondiente o revisa las instrucciones de la cuenta antes de volver a desplegar. Evita eliminar sus volúmenes o recrear los usuarios a ciegas.

[Compose oficial de OpenProject](https://github.com/opf/openproject-docker-compose/tree/stable/18) · [API de OpenProject](https://www.openproject.org/docs/api/introduction/) · [Contenedores oficiales de Nextcloud](https://github.com/nextcloud/docker) · [WebDAV de Nextcloud](https://docs.nextcloud.com/server/stable/developer_manual/client_apis/WebDAV/basic.html)
