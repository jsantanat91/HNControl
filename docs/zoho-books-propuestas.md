# Zoho Books y Propuestas de solución

Desde **Propuestas → Nueva estimación** puedes cotizar a un cliente registrado o partir de una factibilidad viable. Zoho Books asigna el folio y genera su PDF. Al confirmar el envío en el expediente, Zoho Books entrega el correo. **Estimaciones en Zoho** muestra también las creadas directamente en Zoho con opción de descargar el PDF y vincularlas a un expediente.

El estado comercial en Zoho y las firmas en Control son independientes. Un estado `accepted` en Zoho no registra las firmas del cliente y de HN en Control.

## Activar una organización

1. En Zoho Books, confirma el dominio de la cuenta y consulta el ID de la organización en **Manage Organizations**.
2. En la consola de desarrolladores de esa región, utiliza el cliente OAuth de HN Control. Genera un código de autorización con `ZohoBooks.contacts.READ,ZohoBooks.contacts.CREATE,ZohoBooks.contacts.UPDATE,ZohoBooks.estimates.READ,ZohoBooks.estimates.CREATE,ZohoBooks.invoices.READ,ZohoBooks.invoices.CREATE,ZohoBooks.settings.READ`. Conserva también los permisos que ya uses para timbrado, envío y facturación recurrente. Canjea el código en el endpoint de tokens de esa región antes de que expire y conserva el `refresh_token` y las credenciales del cliente.
3. En Control, abre [**Configuración → Zoho Books**](/Admin/System/Configuration?tab=zoho), completa los campos y guarda la conexión. El Client Secret y el Refresh Token se guardan cifrados y permanecen ocultos. Al editar la misma conexión puedes dejar ambos campos en blanco para conservarlos. Si instalaste la integración de lectura anterior, guarda un nuevo token de renovación con los permisos de creación, contactos y facturas.
4. En **Propuestas → Nueva estimación**, elige al cliente y captura los conceptos. El principal y las copias deben estar registrados en el contacto de Zoho. Comprueba el PDF y los destinatarios antes del envío.

Una conexión guardada desde Control tiene prioridad sobre las credenciales del servidor. Si ya hay propuestas, se conserva la organización y región de la conexión para mantener válidos los vínculos existentes. Puedes renovar las credenciales de esa organización. Mantén persistente el volumen de llaves de Data Protection (`/app/dp-keys`) al actualizar o recrear el contenedor.

## Sincronizar un cliente

Usa **Clientes → Ver ficha → Datos y facturación → Sincronizar con Zoho**. El botón también aparece en **Propuestas → Nueva estimación** al elegir el cliente, cuando tu cuenta tiene permisos para sincronizar. Con RFC propio, Control busca una cuenta activa con el mismo RFC en la organización configurada. Revisa el contacto que se reutilizará, los datos que cambiarán o el alta propuesta y confirma. Si aparecen cuentas con el mismo RFC, resuelve la duplicidad en Zoho y vuelve a intentar.

En **Clientes → Editar ficha → Datos para Zoho Books**, captura el nombre fiscal exacto, el nombre para mostrar, las partes del domicilio de facturación, el tratamiento de IVA y los datos del contacto. **Guardar y revisar en Zoho** guarda la ficha en Control y abre la comparación antes de escribir en Zoho. Puedes definir idioma y plazo de pago. Zoho asigna el número al dar de alta y conserva el número de la cuenta vinculada. Si el correo de facturación es distinto, se vincula como persona de contacto dentro del mismo cliente.

Si el RFC está vacío o es genérico, puedes vincular un contacto exclusivo del cliente y cotizar como **Provisional**. La estimación queda ligada a ese contacto y su conversión a factura en Control requiere una estimación nueva. Cuando recibas la información fiscal, guárdala en **Clientes**, confirma nuevamente **Sincronizar con Zoho** y genera una estimación con la cuenta fiscal verificada. Las estimaciones previas conservan su registro.

Una prueba de conexión comprueba la lectura. Si la sincronización solicita permisos adicionales, renueva el token con `ZohoBooks.contacts.CREATE` y `ZohoBooks.contacts.UPDATE`. [Permisos de la API de contactos](https://www.zoho.com/books/api/v3/contacts/)

## Variables del servidor

Cuando no hay una conexión guardada desde Control, puedes suministrar la configuración desde el entorno de despliegue y recrear el contenedor web. Guarda el secreto y el token fuera del repositorio.

| Variable de Docker Compose | Valor |
| --- | --- |
| `HN_ZOHO_BOOKS_DATA_CENTER` | Sufijo de la región, por ejemplo `com` si entras por `books.zoho.com`. |
| `HN_ZOHO_BOOKS_ORGANIZATION_ID` | ID numérico de la organización de Books. |
| `HN_ZOHO_BOOKS_CLIENT_ID` | Identificador del cliente OAuth. |
| `HN_ZOHO_BOOKS_CLIENT_SECRET` | Secreto del cliente OAuth. |
| `HN_ZOHO_BOOKS_REFRESH_TOKEN` | Token autorizado para leer, crear y actualizar contactos, leer impuestos y operar estimaciones y facturas. |

Para una ejecución fuera de Docker, usa las claves equivalentes `ZohoBooks:DataCenter`, `ZohoBooks:OrganizationId`, `ZohoBooks:ClientId`, `ZohoBooks:ClientSecret` y `ZohoBooks:RefreshToken`, por ejemplo a través de .NET User Secrets en desarrollo.

## Operación

- La lectura usa `GET /books/v3/estimates/{estimate_id}` con `organization_id`. El PDF se obtiene de la misma estimación con `accept=pdf`.
- El alta usa `POST /books/v3/estimates` y el envío usa `POST /books/v3/estimates/{estimate_id}/email`. La referencia de HN Control permite recuperar el folio si se pierde la respuesta del alta.
- Si el envío queda pendiente de confirmación, verifica su estado en Zoho Books y usa **Sincronizar** en el expediente. Control registra el intento para evitar repetir el correo.
- Control renueva automáticamente el token de acceso. Si el token de renovación se revoca o cambia la región, actualiza la configuración del entorno.
- Una consulta fallida debe dejar intacto el último registro sincronizado. Control informa cuando faltan credenciales, el ID no se encuentra o Zoho responde con un límite de consultas. Las descargas admiten PDF de hasta 20 MiB.

## Facturación

**Nueva factura** crea un borrador para un cliente con RFC verificado. **Convertir a factura** desde una estimación aceptada de Zoho conserva el vínculo y prepara el borrador. Retenciones y cargos con tratamiento fiscal especial se revisan en Zoho Books. Si el total o la moneda del borrador difieren de la estimación, el detalle solicita corregirlos antes del timbrado. El PDF está disponible desde el detalle. El XML original se habilita cuando Zoho devuelve el UUID confirmado. [API de facturas](https://www.zoho.com/books/api/v3/invoices/)

Antes de crear una factura, verifica que el nombre fiscal, el código postal, el país, el régimen y el tratamiento de IVA correspondan a la cuenta de Zoho. El borrador asocia el correo de facturación cuando se identifica su persona de contacto. Si la ficha tiene plazo de pago y se deja vacío el vencimiento, se usa el plazo de la ficha.

**Timbrar CFDI** usa la solicitud de validación fiscal que también utiliza HN Store. **Actualizar estado** vuelve a consultar el UUID y el estado de envío directamente en Zoho. Cuando el timbrado está confirmado, puedes revisar los destinatarios y confirmar **Enviar factura**. Si Zoho no confirma una solicitud, el registro evita repetirla y permite comprobar el resultado en el proveedor. La disponibilidad de la validación depende de la organización mexicana, el PAC y los datos fiscales. [Facturación electrónica en Zoho Books México](https://www.zoho.com/es-mx/books/help/e-invoicing/)

**Factura recurrente** crea un perfil mensual en Zoho. También puedes partir del detalle de una factura compatible. Para que Zoho envíe las facturas de ese perfil cada mes, abre sus preferencias y elige **Crear y enviar facturas**. Revisa por separado la configuración fiscal del perfil. [Preferencias de facturas recurrentes](https://www.zoho.com/es-mx/books/help/recurring-invoice/preferences.html)

Las consultas vinculan los documentos existentes con el RFC propio del receptor. Cuando solamente hay datos para cotejar el nombre, se usa una coincidencia única sin RFC en conflicto. Puedes abrir la ficha desde el documento y consultar los folios desde **Datos y facturación**. Para las altas y la conversión se requiere coincidencia fiscal.

[API de estimaciones](https://www.zoho.com/books/api/v3/estimates/) · [API de contactos](https://www.zoho.com/books/api/v3/contacts/) · [OAuth de Zoho Books](https://www.zoho.com/books/api/v3/oauth/) · [Regiones y organizaciones](https://www.zoho.com/books/api/v3/introduction/)
