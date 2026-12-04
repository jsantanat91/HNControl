# Zoho Books y Propuestas de solución

Las estimaciones se preparan y envían en Zoho Books. En Control se vincula el ID numérico de la estimación y se consulta su número visible, cliente, estado y PDF. La autorización que se pide para la integración es `ZohoBooks.estimates.READ`.

El estado comercial en Zoho y las firmas en Control son independientes. Un estado `accepted` en Zoho no registra las firmas del cliente y de HN en Control.

## Activar una organización

1. En Zoho Books, confirma el dominio de la cuenta y consulta el ID de la organización en **Manage Organizations**.
2. En la consola de desarrolladores de esa región, crea un cliente OAuth para el servidor. Para una sola organización se puede usar **Self Client**. Genera un código de autorización con `ZohoBooks.estimates.READ` y canjéalo en el endpoint de tokens de esa región antes de que expire. Conserva el `refresh_token` generado y la pareja de identificador y secreto del cliente.
3. En Control, abre **Configuración → Zoho Books**, completa los campos y guarda la conexión. El Client Secret y el Refresh Token se guardan cifrados y permanecen ocultos. Al editar la misma conexión puedes dejar ambos campos en blanco para conservarlos. Elige una estimación existente y prueba que Control pueda leerla y descargar el PDF.
4. En **Ventas → Propuestas de solución**, vincula una estimación por su ID numérico para registrar su PDF y estado.

Una conexión guardada desde Control tiene prioridad sobre las credenciales del servidor. Si ya hay propuestas, se conserva la organización y región de la conexión para mantener válidos los vínculos existentes. Puedes renovar las credenciales de esa organización. Mantén persistente el volumen de llaves de Data Protection (`/app/dp-keys`) al actualizar o recrear el contenedor.

## Variables del servidor

Cuando no hay una conexión guardada desde Control, puedes suministrar la configuración desde el entorno de despliegue y recrear el contenedor web. Guarda el secreto y el token fuera del repositorio.

| Variable de Docker Compose | Valor |
| --- | --- |
| `HN_ZOHO_BOOKS_DATA_CENTER` | Sufijo de la región, por ejemplo `com` si entras por `books.zoho.com`. |
| `HN_ZOHO_BOOKS_ORGANIZATION_ID` | ID numérico de la organización de Books. |
| `HN_ZOHO_BOOKS_CLIENT_ID` | Identificador del cliente OAuth. |
| `HN_ZOHO_BOOKS_CLIENT_SECRET` | Secreto del cliente OAuth. |
| `HN_ZOHO_BOOKS_REFRESH_TOKEN` | Token de renovación con permiso de lectura de estimaciones. |

Para una ejecución fuera de Docker, usa las claves equivalentes `ZohoBooks:DataCenter`, `ZohoBooks:OrganizationId`, `ZohoBooks:ClientId`, `ZohoBooks:ClientSecret` y `ZohoBooks:RefreshToken`, por ejemplo a través de .NET User Secrets en desarrollo.

## Operación

- La lectura usa `GET /books/v3/estimates/{estimate_id}` con `organization_id`. El PDF se obtiene de la misma estimación con `accept=pdf`.
- Control renueva automáticamente el token de acceso. Si el token de renovación se revoca o cambia la región, actualiza la configuración del entorno.
- Una consulta fallida debe dejar intacto el último registro sincronizado. Control informa cuando faltan credenciales, el ID no se encuentra o Zoho responde con un límite de consultas. Las descargas admiten PDF de hasta 20 MiB.

[Estimates API](https://www.zoho.com/books/api/v3/estimates/) · [OAuth de Zoho Books](https://www.zoho.com/books/api/v3/oauth/) · [Regiones y organizaciones](https://www.zoho.com/books/api/v3/introduction/)
