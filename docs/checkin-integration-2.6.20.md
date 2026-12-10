# HN Control → HN Check-In · API comercial v1

Web **2.6.20**, publicada en `master`. La rama `jsantana/checkin-integration-api` se conserva como referencia de la integración inicial. Control es el maestro comercial y de facturación; Check-In es operativo. Esta API **solo lee**. No emite, cancela ni paga facturas; no recibe empleados, rostros, huellas ni evidencias. No requiere SQL ni migraciones nuevas.

## Activar en producción

1. Desplegar Control desde `master` con Web 2.6.20 o posterior por el procedimiento habitual, conservando volúmenes, secretos y base existente. Probar primero en staging y realizar la actualización de producción durante la ventana aprobada. No publicar PostgreSQL.
2. Crear un secreto aleatorio de al menos 32 caracteres (recomendado: `openssl rand -hex 32`). No reutilizar tokens de Support, sesiones, contraseñas de usuario ni la clave JWT.
3. En el stack de Control configurar `HN_CHECKIN_INTEGRATION_ENABLED=true` y `HN_CHECKIN_INTEGRATION_KEY=<secreto>`. El compose los entrega como `CheckInIntegration__Enabled` y `CheckInIntegration__ApiKey`. Sin compose, usar directamente esas dos variables .NET. La clave admite 32–512 caracteres y no se guarda en el repositorio ni en formularios web.
4. Configurar la misma clave exclusivamente en el **backend maestro** de Check-In. Nunca entregarla al navegador, APK ni contenedores operativos de clientes. Esta credencial de plataforma permite buscar el directorio comercial de Control y **no es una credencial por tenant**.
5. Usar HTTPS en el proxy y, preferiblemente, una red privada o una lista de IP de salida del maestro Check-In. No habilitar CORS para consumir este servicio desde navegadores. No registrar cabeceras Authorization ni habilitar logs de cuerpos con secretos.
6. Probar `GET /api/integrations/checkin/v1/capabilities` desde el backend maestro con `Authorization: Bearer <secreto>`. Debe responder `200` y `readOnly: true`. La sesión web de un superadmin NO sustituye este encabezado.

Deshabilitada o clave no válida en configuración: `503`. Credencial ausente/incorrecta: `401` con desafío Bearer. Límite global de 120 solicitudes/minuto, sin cola: `429`. Las respuestas del controlador y los rechazos de autenticación usan `Cache-Control: no-store`. El filtro de autorización se ejecuta antes de la acción. Las claves se comparan como hashes SHA-256 de longitud fija mediante comparación de tiempo constante.

## Contrato HTTP

Base: `https://control.example.com/api/integrations/checkin/v1`.

Todas las rutas son GET, requieren Bearer y entregan JSON camelCase. Las fechas de vigencia son fechas de negocio del contrato; `fetchedAt` es UTC. Los IDs son UUID/GUID persistentes, nunca nombres, teléfonos o RFC. Los nombres y referencias no deben usarse como identificadores de reconciliación.

### Capacidades

`GET /capabilities`

```json
{"apiVersion":1,"service":"HN Control","readOnly":true}
```

### Buscar clientes

`GET /customers?query=empresa&page=1&pageSize=20`

`query` obligatorio de 2–120 caracteres después de recortar espacios; busca nombre o código. No existe listado sin filtro. `page` 1–10000; `pageSize` 1–50. Parámetros fuera de rango: `400`. Incluye clientes activos e inactivos para reconciliar vínculos; excluye prospectos temporales.

```json
{
  "apiVersion": 1,
  "items": [{"id":"b8e5e1ec-81fa-49e1-869b-f7440970d96f","code":"HN-1000","name":"Empresa demostración","status":"active"}],
  "page": 1, "pageSize": 20, "total": 1, "fetchedAt": "2026-12-10T12:00:00Z"
}
```

`status` del cliente: `active` o `inactive`. No se exponen contactos, RFC, domicilios fiscales ni credenciales.

### Contratos de un cliente

`GET /customers/{customerId}/contracts?page=1&pageSize=50`

Mismos límites de página. Cliente inexistente o prospecto: `404`. Incluye contratos vencidos/futuros para que el maestro pueda detectar cambios, no para autorizarlos automáticamente.

```json
{
  "apiVersion": 1,
  "customer": {"id":"b8e5e1ec-81fa-49e1-869b-f7440970d96f","code":"HN-1000","name":"Empresa demostración","status":"active"},
  "items": [{
    "id":"889d9929-9c89-4dfc-b309-412129cd68df",
    "customerId":"b8e5e1ec-81fa-49e1-869b-f7440970d96f",
    "reference":"CON-1000", "serviceId":"889d9929-9c89-4dfc-b309-412129cd68df",
    "serviceName":"HN Check-In Corporate", "serviceType":"Otro", "status":"active",
    "startDate":null, "endDate":null, "branch":"Matriz",
    "billing":{"status":"active","planCount":1,"activePlanCount":1,"hasUnpaidIssuedInvoices":false,"lastIssuedAt":null}
  }],
  "page":1,"pageSize":50,"total":1,"fetchedAt":"2026-12-10T12:00:00Z"
}
```

- Cada servicio contratado de Control es un `ClientServiceContract`; `serviceId` **es el mismo GUID que `id` del contrato**, no un ID de inventario técnico de Support. `reference` es el número de contrato y, si está vacío, el GUID. `serviceName` es la etiqueta del contrato; `serviceType` es la categoría actual de Control.
- `status`: `customer_inactive` si el cliente está inactivo; luego `expired` si terminó antes de la fecha UTC actual; `scheduled` si comienza después; en otro caso `active`. La fecha final incluye su día completo. Sin fechas se considera vigente según los datos actuales de Control. **No hay un estado explícito de cancelación/suspensión en el modelo de contratos existente**: revisar con el área comercial y no tratar este valor como prueba legal o cobro confirmado.
- `billing.status`: prioridad `active` → `paused` → `draft` → `completed`; `not_configured` si no hay planes locales ligados al mismo cliente y contrato.
- `hasUnpaidIssuedInvoices` indica únicamente un comprobante local `Sent` + `Vigente` + `IsPaid=false`. No significa vencimiento, deuda confirmada ni consulta de saldo en tiempo real a Zoho/SAT. `lastIssuedAt` es la última fecha local `SentAt` de esos comprobantes vigentes. No se exponen importes, cuentas, notas, CFDI, PDFs ni métodos de pago.

### Verificar un vínculo exacto

`GET /customers/{customerId}/contracts/{contractId}`

```json
{"apiVersion":1,"customer":{"id":"b8e5e1ec-81fa-49e1-869b-f7440970d96f","code":"HN-1000","name":"Empresa demostración","status":"active"},"contract":{"id":"889d9929-9c89-4dfc-b309-412129cd68df","customerId":"b8e5e1ec-81fa-49e1-869b-f7440970d96f","reference":"CON-1000","serviceId":"889d9929-9c89-4dfc-b309-412129cd68df","serviceName":"HN Check-In Corporate","serviceType":"Otro","status":"active","startDate":null,"endDate":null,"branch":"Matriz","billing":{"status":"not_configured","planCount":0,"activePlanCount":0,"hasUnpaidIssuedInvoices":false,"lastIssuedAt":null}},"fetchedAt":"2026-12-10T12:00:00Z"}
```

`404` si cualquiera no existe o si el contrato pertenece a otro cliente. El maestro Check-In debe verificar esta ruta al guardar el vínculo, conservando ambos GUID y el tenant correspondiente. Puede vincular un contrato histórico o inactivo para trazabilidad si muestra su estado y fecha de verificación; ese vínculo no autoriza la activación del tenant o sus módulos. **Control no elige los módulos de Check-In**: los asigna explícitamente el superadmin de plataforma después de la revisión comercial. Un error de red o un resumen de facturación no debe suspender ni borrar automáticamente datos/operación. Validar manualmente los cambios comerciales antes de cambiar una licencia.

## Rotación, revocación y comprobación

- Rotar mediante una clave nueva aleatoria, actualizar las variables en Control y en el maestro Check-In, y recrear únicamente ambos servicios en una ventana coordinada. La clave anterior deja de servir inmediatamente; no se aceptan claves históricas. Conservarlas únicamente en el gestor de secretos, nunca en logs, incidencias o commits.
- Revocar de emergencia: `HN_CHECKIN_INTEGRATION_ENABLED=false` y recrear Control. La API responde `503` incluso con una sesión o clave anterior válida. No elimina vínculos históricos.
- Ensayar en base aislada con `dotnet run --project HNControl.Web.Tests -- --checkin-integration`. Cubre autenticación, límites, proyecciones mínimas, paginación, estados, no mezcla entre clientes y lectura sin escrituras. No accede a servicios ni bases de producción.
- Esta versión no despliega automáticamente la integración ni crea un tenant o contrato. La prueba real entre servicios se realiza después de publicar ambas ramas en staging con secretos propios.
