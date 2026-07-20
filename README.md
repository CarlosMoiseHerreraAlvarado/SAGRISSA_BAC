# 🚀 SAGRISA API — Sistema de Gestión REST

[![.NET 8 LTS](https://img.shields.io/badge/.NET-8.0_LTS-512BD4?style=for-the-badge&logo=dotnet)](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)
[![Architecture](https://img.shields.io/badge/Architecture-Clean_Architecture-0052FF?style=for-the-badge)](https://learn.microsoft.com/en-us/dotnet/architecture/modern-web-apps-azure/common-web-application-architectures)
[![Status](https://img.shields.io/badge/Status-Fase_Inicial_Mock_Data-orange?style=for-the-badge)](#estado-actual-del-proyecto)

Backend desarrollado bajo estándares modernos con **ASP.NET Core Web API (.NET 8 LTS)** para el ecosistema institucional e integraciones del sistema **SAGRISA**.

---

## 📝 Descripción del Estado Actual

El proyecto se encuentra en su **Fase Inicial de Homologación Estructural**. Todos los endpoints actuales exponen información simulada (*mock data*), estructurada bajo contratos e interfaces de negocio definidos con base en las tablas reales que compartió el cliente.

Esta estrategia permite:
1. **Validación temprana** de los contratos REST mediante Swagger y Postman.
2. **Desacoplamiento frontend/integraciones**, sin depender de la base de datos final.
3. **Migración ordenada** hacia persistencia real una vez se resuelvan los bloqueantes de acceso (ver sección de abajo), sin tener que rehacer controladores ni contratos.

> ⚠️ Esta fase es intencionalmente **solo de simulación**, confirmado directamente por el ingeniero del cliente: por ahora no hay ruta ni acceso a la base real, por lo tanto ningún endpoint debe intentar conectarse a SQL Server, Mirror SQL, ni Dynamics 365 todavía.

---

## ⚠️ Alcance actual y bloqueantes

| Ítem | Estado |
|---|---|
| Acceso de red / credenciales al Mirror SQL | 🔴 Sin definir — confirmado por el ingeniero |
| INT-004 — mecanismo de escritura hacia Dynamics 365 | 🔴 Sin definir |
| Campo que identifica al usuario en el login (`Pin` / `CodVendedor` / `email`) | 🟡 Pendiente de confirmar |
| Estructura real de la tabla de Productos | 🟡 No entregada — `Producto` es un modelo **temporal** creado para poder simular el detalle de pedidos, no corresponde a una tabla confirmada por el cliente |
| Significado de campos `estatus`, `EstadoBac`, `idBac`, `orderCaf`, `idClieCaf`, `ErrCorreo` en Pedidos Encabezado | 🟡 Pendiente de confirmar con el ingeniero |

---

## 🏛️ Diseño de Arquitectura (Clean Architecture)

```text
Sagrisa (Solución)
├── 💻 Sagrisa.API             [Presentación / REST Entrypoint]
├── ⚙️ Sagrisa.Application     [Lógica de Aplicación / Casos de Uso]
├── 📦 Sagrisa.Domain          [Núcleo del Negocio / Entidades]
├── 🛠️ Sagrisa.Infrastructure  [Acceso a Datos / Agentes Externos]
└── 🧪 Sagrisa.UnitTests       [Pruebas Unitarias automatizadas]
```

- **Sagrisa.API** → Controladores REST, inyección global, middlewares, Swagger.
- **Sagrisa.Application** → Casos de uso, interfaces, DTOs, servicios.
- **Sagrisa.Domain** → Entidades puras, enums, constantes.
- **Sagrisa.Infrastructure** → Repositorios, inyección de dependencias, acceso a datos.
- **Sagrisa.UnitTests** → Pruebas automatizadas con xUnit sobre Application y Domain.

### 🔄 Flujo Transaccional de Datos

```text
[ Cliente / Consumidor ]
          │
          ▼
   ┌─────────────┐
   │ Controllers │  (Sagrisa.API)
   └──────┬──────┘
          │
          ▼
   ┌─────────────┐
   │  Services   │  (Sagrisa.Application)
   └──────┬──────┘
          │
          ▼
   ┌─────────────┐
   │Repositories │  (Sagrisa.Infrastructure)
   └──────┬──────┘
          │
          ▼
   ┌─────────────┐
   │ Mock Data   │  (Persistencia real pendiente — ver bloqueantes)
   └─────────────┘
```

---

## 🛡️ Principios Técnicos

- **Seguridad:** nunca exponer entidades del Domain en respuestas HTTP — solo DTOs (ej. `Token`, `Pin` y `FechaSesion` de `Usuario` no se envían al frontend).
- **Datos heredados:** campo `Pin` (`nchar(10)`) tratado siempre como `string` y limpiado con `.Trim()` — nunca convertido a número, por los ceros a la izquierda.
- **Errores limpios (diseño planeado, aún no implementado):** un middleware global capturará las excepciones y devolverá respuestas JSON estandarizadas, por ejemplo:

```json
{
  "success": false,
  "error": {
    "code": "CLIENTE_BLOQUEADO",
    "message": "El cliente seleccionado se encuentra bloqueado por la administración."
  }
}
```

---

## 📌 Estado Actual del Proyecto

- [x] Estructuración base con Clean Architecture (.NET 8)
- [x] Controladores REST iniciales
- [x] Swagger/OpenAPI integrado
- [x] DTOs nativos para respuestas uniformes
- [x] Módulos base con datos simulados: Autenticación, Clientes, Pedidos, Productos *(este último es mock temporal, ver bloqueantes)*
- [x] Repositorios mock inyectados
- [ ] Middleware global de excepciones
- [ ] Pruebas unitarias en `Sagrisa.UnitTests`
- [ ] Persistencia real (pendiente de acceso al Mirror SQL y definición de INT-004)

---

## 🚀 Endpoints Disponibles

### 🔒 Auth
- `POST /api/auth/login` → Valida credenciales y emite token *(datos simulados)*

### 🛠️ Diagnóstico
- `GET /api/test` → Health check básico

### 👥 Usuarios
- `GET /api/usuarios` → Lista de usuarios *(datos simulados)*
- `GET /api/usuarios/{pin}` → Perfil por PIN *(datos simulados)*

### 💼 Clientes
- `GET /api/clientes` → Nómina de clientes *(datos simulados)*
- `GET /api/clientes/{codigo}` → Información corporativa y financiera *(datos simulados)*

### 🛒 Productos
- `GET /api/productos` → Inventario *(datos simulados — entidad temporal, ver bloqueantes)*

### 📦 Pedidos
- `GET /api/pedidos` → Historial consolidado *(datos simulados)*
- `GET /api/pedidos/{numero}` → Detalle completo de un pedido *(datos simulados)*

---

## 👥 División de Trabajo

- **Infraestructura/Dominio:** entidades, interfaces, repositorios mock, futura persistencia con Dapper.
- **Servicios/API:** endpoints, validación con FluentValidation, DTOs, control de excepciones.

---

## 🛠️ Stack Tecnológico

- **Runtime:** ASP.NET Core Web API (.NET 8 LTS)
- **DB Engine:** SQL Server / Mirror SQL (planificado, pendiente de acceso)
- **Micro-ORM:** Dapper (planificado)
- **Testing:** xUnit
- **Docs:** Swagger/OpenAPI
- **Pruebas manuales:** Postman
