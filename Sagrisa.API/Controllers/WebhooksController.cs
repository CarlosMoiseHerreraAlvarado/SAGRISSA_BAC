using Microsoft.AspNetCore.Mvc;

namespace Sagrisa.API.Controllers;

[ApiController]
[Route("api/webhooks")]
public sealed class WebhooksController : ControllerBase
{
    [HttpPost("{**route}")]
    public IActionResult DisabledWebhook() => StatusCode(StatusCodes.Status410Gone, new
    {
        success = false,
        message = "Este endpoint de webhooks no está habilitado."
    });
}
