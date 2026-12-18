# WhatsApp en HN Control

La bandeja está en **Sistema → WhatsApp** para administradores y superadministradores. Recibe mensajes nuevos desde la suscripción de Meta. No importa el historial anterior de Store.

## Conexión

1. Despliega `hncontrol_web` con los mismos archivos, variables y volúmenes del stack existente. Al arrancar, Control crea dos tablas. Si el rol de PostgreSQL carece de permiso para crearlas, aplica `HNControl.Web/Sql/20261218_whatsapp_inbox.sql` con el propietario y concede al rol de la aplicación los permisos de lectura y escritura necesarios.
2. Abre **Sistema → Configuración → WhatsApp**. Activa la integración. Comprueba el Phone Number ID, el WABA ID, la versión de la API, el token de acceso y los nombres de plantilla. Guarda y prueba la conexión.
3. Define un token privado de verificación y registra el App Secret de la aplicación de Meta en la misma pestaña. El App Secret sirve para validar la firma de cada solicitud. El Access Token autoriza los envíos. Si cambias de cuenta o línea, registra el App Secret de la nueva conexión.
4. En la aplicación de Meta destinada a Control, registra la URL HTTPS mostrada por Control, usa el mismo token de verificación y suscribe el campo `messages` de WhatsApp Business Account. Confirma la suscripción de la aplicación al WABA correspondiente. No sustituyas el callback de Store. Si ambas instalaciones usan la misma aplicación de Meta, separa sus suscripciones o prepara un distribuidor que conserve el cuerpo y la firma originales.
5. Permite GET y POST en `/api/whatsapp/webhook` sin retos interactivos del proxy. Conserva `X-Hub-Signature-256` y el cuerpo sin modificaciones. Evita registrar la cadena de consulta del desafío de verificación.
6. Desde un contacto de prueba, escribe al número de Control. Abre la bandeja, busca su usuario completo, revisa el ID y responde. Comprueba que el estado cambie de aceptado a entregado cuando llegue la confirmación de Meta.

## Operación

- La búsqueda admite nombre, teléfono, BSUID y @usuario. Los nombres pueden cambiar. Control responde al identificador de la conversación seleccionada. La prueba por @usuario exige una coincidencia única con actividad durante las últimas 24 horas.
- Al cerrar la ventana de 24 horas, la bandeja deja de permitir texto libre. Para alertas internas de tickets usa teléfonos o BSUID separados por comas. Los avisos de acceso y nómina siguen limitados a teléfonos.
- Cada conversación muestra hasta 100 mensajes recientes. El contenido de texto queda cifrado con las claves de protección de datos de la aplicación. Conserva esas claves al actualizar o restaurar. Para adjuntos se muestra el tipo y, si existe, el pie de archivo. La bandeja no descarga los archivos.
- Un mismo mensaje recibido dos veces se registra una vez por línea y cuenta. Un cambio de estado necesita el ID de mensaje y un destinatario coincidente. La confirmación inicial de Meta solo acredita aceptación de la solicitud.

[Documentación de Meta sobre nombres de usuario y BSUID](https://developers.facebook.com/documentation/business-messaging/whatsapp/business-scoped-user-ids/)
