# Reporte de Evidencia QA Pre-Azure — SAGRISA API (.NET 10 LTS, 0 % DDL)

- **Base de datos probada:** `MovilDiciembre_Analisis` (respaldo nativo virgen de diciembre, verificado `OBJECT_ID('dbo.clientes') IS NULL`, **0 % DDL**)
- **Runtime:** `.NET 10 LTS` (`10.0.405`, build Release `0` advertencias / `0` errores)
- **Almacenamiento auxiliar:** Azurite real (`127.0.0.1:10002`, tabla `SagrisaPwaMetadata`)
- **Frontend:** `sagrisa_frontend` (`main @ 8e66963`, `npm run build` limpio)

---

## 1. Suite de Pruebas Unitarias y Arranque Fail-Closed

| Validación | Resultado |
| :--- | :--- |
| `dotnet test Sagrisa.sln` (`.NET 10`) | **170 / 170 aprobadas** (`0` errores, `1 s`) — incluye 12 tests de `Promotor` y 6 casos `[Theory]` de `SqlServerUsuarioRepository.BuildNativeClientSelectSql` sin `dbo.clientes` |
| Arranque Fail-Closed en `ASPNETCORE_ENVIRONMENT=Production` | **7 / 7 escenarios abortaron arranque** (`PwaStorage` vacío, `JwtSecret < 32`, sin `Cors`, `InMemory`, sin `SqlServer`, `M365 Graph` sin credenciales, `Issuer` vacío) |

---

## 2. Certificación Funcional sobre Base Virgen (`MovilDiciembre_Analisis`, `0` escrituras)

Snapshot de integridad:
- `BEFORE`: `PedidoEncabezado=21 | PedidoDetalle=57 | CalenReportCobros=86 | CalenReportFacturas=161 | CorreosPendientes(Procesado=0)=425`
- `AFTER`: `PedidoEncabezado=21 | PedidoDetalle=57 | CalenReportCobros=86 | CalenReportFacturas=161 | CorreosPendientes(Procesado=0)=425` (**0 escrituras**)

| Rol / Caso | Endpoints probados | HTTP | Observación verificada |
| :--- | :--- | :---: | :--- |
| **Cliente SV** (`SVC0941`) | `POST /api/auth/login`, `GET /api/auth/me`, `/api/accounts/me`, `/api/invoices` | `200` | Resuelto vía `dbo.TClientes` (`EL SALVADOR`, `43` facturas SV reales, `199 ms`). |
| **Cliente GT** (`GTC0139`) | `POST /api/auth/login`, `GET /api/auth/me`, `/api/accounts/me`, `/api/invoices` | `200` | Resuelto vía `dbo.TClientesGT` (`GUATEMALA`, `/auth/me 26 ms`, `/invoices 172 ms`). |
| **Vendedor SV** (`01166175-4`) | `POST /api/auth/login`, `/api/clientes`, `/api/productos`, `/api/goals/resumen` | `200` | Cartera SV aislada, moneda `USD`; `/approvals` y `/analytics` → `403`. |
| **Vendedor GT** (`2229362230301`) | `POST /api/auth/login`, `/api/goals/resumen` | `200` | Moneda `GTQ` (`57 ms`). |
| **Supervisor** (`04248054-7`) | `POST /api/auth/login`, `/api/goals?pais=SV`, `/api/approvals` | `200` | Solo división Industrial; `POST /api/approvals/{id}/decision` → `403`. |
| **Gerente** (`SVJVASQUEZ`) | `POST /api/auth/login`, `/api/approvals`, `/api/goals`, `/api/team` | `200` | Solo división Agrícola (`/approvals 33 ms`). |
| **Director** (`SVCEMOREIRA`) | `POST /api/auth/login`, `/api/invoices`, `/api/analytics`, `/api/pedidos/{num}`, `/api/test` | `200` | `/invoices 89 ms`, `/analytics 586 ms`, smoke `PwaStorage` (`GET /api/pedidos/15565211111` → `200`, `181 ms`); `POST decision` → `403`. |
| **Promotor** (`Rol='PRO'`) | Suite unitaria (`ProductosControllerTests` + `RoleAuthorizationTests`) | N/A SQL | **12/12 tests unitarios aprobados** (enmascarado `Precio = 0` y `403` fuera de alcance). Sin prueba directa en SQL Server porque el respaldo virgen no incluye aún usuario `Rol='PRO'` (lo creará SAGRISA). |

---

## 3. Rate Limiting, Idempotencia Multi-Instancia y Concurrencia SQL

- **Rate Limiter `auth` + `X-Forwarded-For` (`ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`):** `20` intentos admitidos y `HTTP 429` exacto en el intento `#21` para una IP; otra IP simultánea recibió `200 OK` (`173 ms`).
- **Idempotencia multi-instancia en Azurite real (`SagrisaPwaMetadata`):** carrera concurrente de 5 intentos paralelos en `pedido` y `cobro` → estrictamente `1/5` aceptado y `4/5` rechazados (`409 Conflict`).
- **Bloqueo exclusivo `sys.sp_getapplock` en 2 sesiones SQL reales (0 escrituras en tablas):** Sesión 1 = `0`, Sesión 2 mientras bloqueado = `-1`, Sesión 2 tras `sp_releaseapplock` = `0`.

---

## 4. Prueba de Carga Concurrente (60 requests sobre 2 instancias `:5055` y `:5056` en `MovilDiciembre_Analisis`)

- **Resultado global:** **60 / 60 `200 OK`** (`0 %` errores `5xx`) · `p50 = 197 ms` · `p95 = 630 ms` · `p99 = 698 ms` · `max = 698 ms`.

| Endpoint | Solicitudes `200 OK` | `p50` | `p95` | `max` |
| :--- | :---: | :---: | :---: | :---: |
| `GET /api/clientes` | `10 / 10` | `182 ms` | `197 ms` | `197 ms` |
| `GET /api/invoices` (Director) | `10 / 10` | `190 ms` | `220 ms` | `220 ms` |
| `GET /api/goals/resumen` | `10 / 10` | `196 ms` | `245 ms` | `245 ms` |
| `GET /api/productos` | `10 / 10` | `144 ms` | `303 ms` | `303 ms` |
| `GET /api/invoices` (Cliente SV) | `10 / 10` | `276 ms` | `488 ms` | `488 ms` |
| `GET /api/analytics` (Director) | `10 / 10` | `612 ms` | `698 ms` | `698 ms` |
