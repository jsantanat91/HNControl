# Zoho Books y Propuestas de solución

Desde una factibilidad viable en Control puedes armar la estimación y guardarla como borrador en Zoho Books. Zoho asigna su folio y genera su PDF. Al confirmar el envío en Control, Zoho Books entrega el correo. También puedes vincular una estimación anterior por su ID numérico.

El estado comercial en Zoho y las firmas en Control son independientes. Un estado `accepted` en Zoho no registra las firmas del cliente y de HN en Control.

## Activar una organización

1. En Zoho Books, confirma el dominio de la cuenta y consulta el ID de la organización en **Manage Organizations**.
2. En la consola de desarrolladores de esa región, crea un cliente OAuth para el servidor. Para una sola organización se puede usar **Self Client**. Genera un código de autorización con `ZohoBooks.contacts.READ,ZohoBooks.estimates.READ,ZohoBooks.estimates.CREATE,ZohoBooks.invoices.READ`. Canjéalo en el endpoint de tokens de esa región antes de que expire y conserva el `refresh_token` y las credenciales del cliente.
3. En Control, abre [**Configuración → Zoho Books**](/Admin/System/Configuration?tab=zoho), completa los campos y guarda la conexión. El Client Secret y el Refresh Token se guardan cifrados y permanecen ocultos. Al editar la misma conexión puedes dejar ambos campos en blanco para conservarlos. Si instalaste la integración de lectura anterior, guarda un nuevo token de renovación con los permisos de creación, contactos y facturas.
4. En **Propuestas → Nueva estimación**, elige una factibilidad viable y captura los conceptos. Control usa el RFC propio de la ficha de HN Control para verificar una cuenta activa de Zoho. Busca por su nombre, correo o ID de cliente en Zoho si aparece con otra razón comercial. Si la búsqueda devuelve varias cuentas con el mismo RFC, comprueba el ID que usa la empresa. El principal y las copias deben estar registrados en ese contacto de Zoho. Comprueba el PDF y los destinatarios antes del envío.

Una conexión guardada desde Control tiene prioridad sobre las credenciales del servidor. Si ya hay propuestas, se conserva la organización y región de la conexión para mantener válidos los vínculos existentes. Puedes renovar las credenciales de esa organización. Mantén persistente el volumen de llaves de Data Protection (`/app/dp-keys`) al actualizar o recrear el contenedor.

## Variables del servidor

Cuando no hay una conexión guardada desde Control, puedes suministrar la configuración desde el entorno de despliegue y recrear el contenedor web. Guarda el secreto y el token fuera del repositorio.

| Variable de Docker Compose | Valor |
| --- | --- |
| `HN_ZOHO_BOOKS_DATA_CENTER` | Sufijo de la región, por ejemplo `com` si entras por `books.zoho.com`. |
| `HN_ZOHO_BOOKS_ORGANIZATION_ID` | ID numérico de la organización de Books. |
| `HN_ZOHO_BOOKS_CLIENT_ID` | Identificador del cliente OAuth. |
| `HN_ZOHO_BOOKS_CLIENT_SECRET` | Secreto del cliente OAuth. |
| `HN_ZOHO_BOOKS_REFRESH_TOKEN` | Token de renovación autorizado para leer contactos y facturas y para leer, crear y enviar estimaciones. |

Para una ejecución fuera de Docker, usa las claves equivalentes `ZohoBooks:DataCenter`, `ZohoBooks:OrganizationId`, `ZohoBooks:ClientId`, `ZohoBooks:ClientSecret` y `ZohoBooks:RefreshToken`, por ejemplo a través de .NET User Secrets en desarrollo.

## Operación

- La lectura usa `GET /books/v3/estimates/{estimate_id}` con `organization_id`. El PDF se obtiene de la misma estimación con `accept=pdf`.
- El alta usa `POST /books/v3/estimates` y el envío usa `POST /books/v3/estimates/{estimate_id}/email`. La referencia de HN Control permite recuperar el folio si se pierde la respuesta del alta.
- Si el envío queda pendiente de confirmación, verifica su estado en Zoho Books y usa **Sincronizar** en el expediente. Control registra el intento para evitar repetir el correo.
- Control renueva automáticamente el token de acceso. Si el token de renovación se revoca o cambia la región, actualiza la configuración del entorno.
- Una consulta fallida debe dejar intacto el último registro sincronizado. Control informa cuando faltan credenciales, el ID no se encuentra o Zoho responde con un límite de consultas. Las descargas admiten PDF de hasta 20 MiB.

## Facturación

**Facturación** usa la misma organización para consultar folios, estados, pagos y saldos. Descarga el PDF original y, cuando Zoho confirma el timbrado, el XML que corresponde al UUID de la factura. Esta fase opera en modo de consulta. Los cobros y la emisión fiscal se gestionan en Zoho Books. [API de facturas](https://www.zoho.com/books/api/v3/invoices/)

[API de estimaciones](https://www.zoho.com/books/api/v3/estimates/) · [API de contactos](https://www.zoho.com/books/api/v3/contacts/) · [OAuth de Zoho Books](https://www.zoho.com/books/api/v3/oauth/) · [Regiones y organizaciones](https://www.zoho.com/books/api/v3/introduction/)
