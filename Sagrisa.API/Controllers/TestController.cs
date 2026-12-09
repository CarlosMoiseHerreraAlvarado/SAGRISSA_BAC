using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Sagrisa.Domain.Common;

namespace Sagrisa.API.Controllers
{
    [Authorize(Roles = "Admin,Director")]
    [Route("api/[controller]")]
    public class TestController(IConfiguration configuration) : SagrisaBaseController
    {
        [HttpGet]
        [ProducesResponseType(typeof(ApiResponse<object>), StatusCodes.Status200OK)]
        public IActionResult GetStatus()
        {
            var provider = configuration["Database:Provider"] ?? "SqlServer";
            var statusInfo = new
            {
                Status = "Online",
                Timestamp = DateTime.UtcNow,
                Environment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Production",
                Version = "1.2.0",
                Platform = ".NET 10 LTS - Clean Architecture",
                DatabaseProvider = provider,
                Integration = $"SAGRISA PWA + {provider}"
            };

            return Ok(ApiResponse<object>.Ok(statusInfo, "API SAGRISA funcionando correctamente"));
        }
    }
}
