# 🚀 SAGRISA API — Sistema de Gestión REST

[![.NET 8 LTS](https://img.shields.io/badge/.NET-8.0_LTS-512BD4?style=for-the-badge&logo=dotnet)](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)
[![Architecture](https://img.shields.io/badge/Architecture-Clean_Architecture-0052FF?style=for-the-badge)](https://learn.microsoft.com/en-us/dotnet/architecture/modern-web-apps-azure/common-web-application-architectures)
[![Status](https://img.shields.io/badge/Status-Initial_Phase_/_Mock_Data-⚡_Orange?style=for-the-badge)](#estado-actual-del-proyecto)

Backend de alto rendimiento desarrollado bajo estándares modernos con **ASP.NET Core Web API (.NET 8 LTS)** para el ecosistema institucional e integraciones del sistema **SAGRISA**.

---

## 📝 Descripción del Estado Actual

El proyecto se encuentra en su **Fase Inicial de Homologación Estructural**. Todos los endpoints actuales exponen información simulada (*mock data*) estructurada rigurosamente bajo contratos e interfaces de negocio bien definidos. 

Esta estrategia permite:
1. **Validación Temprana:** Consistencia de contratos REST mediante Swagger y Postman.
2. **Desacoplamiento Frontend/Integraciones:** Integraciones tempranas sin depender de la base de datos final.
3. **Migración Transparente:** Persistencia real hacia **SQL Server** se activará en infraestructura sin alterar lógica ni controladores.

---

## 🏛️ Diseño de Arquitectura (Clean Architecture)

```text
Sagrisa (Solución)
├── 💻 Sagrisa.API             [Presentación / REST Entrypoint]
├── ⚙️ Sagrisa.Application     [Lógica de Aplicación / Casos de Uso]
├── 📦 Sagrisa.Domain          [Núcleo del Negocio / Entidades]
├── 🛠️ Sagrisa.Infrastructure  [Acceso a Datos / Agentes Externos]
└── 🧪 Sagrisa.UnitTests       [Pruebas Unitarias automatizadas]
Sagrisa.API → Controladores REST, inyección global, middlewares, Swagger.

Sagrisa.Application → Casos de uso, interfaces, DTOs, servicios.

Sagrisa.Domain → Entidades puras, enums, constantes.

Sagrisa.Infrastructure → Repositorios, inyección de dependencias, acceso a SQL Server.

Sagrisa.UnitTests → Pruebas automatizadas con xUnit sobre Application y Domain.

🔄 Flujo Transaccional de Datos
plaintext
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
   │ SQL Server  │  (Persistencia Real - Mock en Transición)
   └─────────────┘
🛡️ Principios Técnicos
Seguridad: Nunca exponer entidades del Domain en respuestas HTTP. Solo DTOs.

Datos heredados: Campos Pin tratados como string y limpiados con .Trim().

Errores limpios: Middleware global captura excepciones y devuelve respuestas JSON estandarizadas.

Ejemplo:

json
{
  "success": false,
  "error": {
    "code": "CLIENTE_BLOQUEADO",
    "message": "El cliente seleccionado se encuentra bloqueado por la administración."
  }
}
📌 Estado Actual del Proyecto
[x] Estructuración base con Clean Architecture (.NET 8).

[x] Controladores REST iniciales.

[x] Swagger/OpenAPI integrado.

[x] DTOs nativos para respuestas uniformes.

[x] Módulos base: Productos, Autenticación, Clientes, Pedidos.

[x] Repositorios Mock inyectados.

[ ] Middleware global de excepciones.

[ ] Pruebas unitarias en Sagrisa.UnitTests.

[ ] Persistencia real con SQL Server + Dapper.

🚀 Endpoints Disponibles
🔒 Auth  
POST /api/auth/login → Valida credenciales y emite token.

🛠️ Diagnóstico  
GET /api/test → Health check básico.

👥 Usuarios  
GET /api/usuarios → Lista de usuarios activos.
GET /api/usuarios/{pin} → Perfil detallado por PIN.

💼 Clientes  
GET /api/clientes → Nómina de clientes.
GET /api/clientes/{codigo} → Información corporativa y financiera.

🛒 Productos  
GET /api/productos → Inventario activo.

📦 Pedidos  
GET /api/pedidos → Historial consolidado.
GET /api/pedidos/{numero} → Detalle completo de un pedido.

👥 División de Trabajo
Infraestructura/Dominio: Entidades, interfaces, repositorios mock, persistencia con Dapper.

Servicios/API: Endpoints, validación con FluentValidation, DTOs, control de excepciones.

🛠️ Stack Tecnológico
Runtime: ASP.NET Core Web API (.NET 8 LTS).

DB Engine: SQL Server (planificado).

Micro-ORM: Dapper (en desarrollo).

Testing: xUnit.

Docs: Swagger/OpenAPI.

Pruebas: Postman.
