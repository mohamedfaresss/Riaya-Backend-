using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Riaya.Application.Features.Payments.DTOs;
using Riaya.Application.Features.Payments.Interfaces;
using System.Security.Claims;

namespace Riaya.API.Controllers;

[ApiController]
[Route("api/payments")]
public class PaymentController : ControllerBase
{
    private readonly IPaymentService _service;

    public PaymentController(IPaymentService service)
    {
        _service = service;
    }

    [HttpPost("initiate")]
    [Authorize(Roles = "Patient")]
    public async Task<IActionResult> Initiate([FromBody] InitiatePaymentRequest request)
    {
        var userId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var clinicId = Guid.Parse(User.FindFirst("clinicId")!.Value);
        var result = await _service.InitiatePaymentAsync(userId, clinicId, request);
        return Ok(result);
    }

    [HttpPost("callback")]
    [AllowAnonymous]
    public async Task<IActionResult> Callback([FromBody] PaymobCallbackDto callback, [FromQuery] string? hmac)
    {
        // Paymob sends the signature as a query string parameter; the body is not trusted on its own.
        var signature = string.IsNullOrWhiteSpace(hmac) ? callback.Obj?.Hmac : hmac;

        var handled = await _service.HandleCallbackAsync(callback, signature);

        if (!handled)
            return Unauthorized();

        return Ok();
    }
}
