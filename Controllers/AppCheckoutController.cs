using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Veiculando.WhiteLabel.Api.Services;

namespace Veiculando.WhiteLabel.Api.Controllers;

/// <summary>
/// Cotação server-side do carrinho. O preço, a campanha e o período são
/// revalidados antes de qualquer gravação de Pedido. As regras ficam em
/// <see cref="CheckoutPedidos"/>; aqui só a entrada e a resposta HTTP.
/// </summary>
[ApiController]
[Route("api/wl/app/checkout")]
[Authorize]
public sealed class AppCheckoutController : ControllerBase
{
    private readonly CheckoutPedidos _checkout;

    public AppCheckoutController(CheckoutPedidos checkout) => _checkout = checkout;

    [HttpPost("quote")]
    [EnableRateLimiting(Startup.RateLimitEscrita)]
    public async Task<IActionResult> Quote([FromBody] QuoteRequest request, CancellationToken ct)
    {
        if (!TryUser(out var userId)) return Unauthorized();
        if (request?.PieceIds == null || request.PieceIds.Length == 0 || request.PieceIds.Length > 100 ||
            request.PieceIds.Any(id => id <= 0) || request.PieceIds.Distinct().Count() != request.PieceIds.Length ||
            request.CampaignId <= 0 || string.IsNullOrWhiteSpace(request.PeriodCode))
            return BadRequest(new { message = "Informe peças, campanha e período válidos." });

        return Responder(await _checkout.CotarAsync(User, userId, request.PieceIds, request.CampaignId, request.PeriodCode, ct));
    }

    [HttpPost("orders")]
    [EnableRateLimiting(Startup.RateLimitEscrita)]
    public async Task<IActionResult> Orders([FromBody] OrderRequest request, CancellationToken ct)
    {
        if (!TryUser(out var userId)) return Unauthorized();
        if (request == null || request.QuoteId == Guid.Empty || !request.TermsAccepted ||
            string.IsNullOrWhiteSpace(request.TermsVersion) || request.TermsVersion.Length > 40 ||
            !Request.Headers.TryGetValue("Idempotency-Key", out var keyHeader) ||
            keyHeader.Count != 1 || string.IsNullOrWhiteSpace(keyHeader[0]) || keyHeader[0].Length > 128)
            return BadRequest(new { message = "Informe cotação, aceite dos termos e chave de idempotência." });

        return Responder(await _checkout.FecharAsync(User, userId, request.QuoteId, request.TermsVersion, keyHeader[0], ct));
    }

    /// <summary>Salva o carrinho como simulação (VEI-SUP-62); ver <see cref="CheckoutPedidos.SimularAsync"/>.</summary>
    [HttpPost("simulations")]
    [EnableRateLimiting(Startup.RateLimitEscrita)]
    public async Task<IActionResult> Simulations([FromBody] QuoteRequest request, CancellationToken ct)
    {
        if (!TryUser(out var userId)) return Unauthorized();
        if (request?.PieceIds == null || request.PieceIds.Length == 0 || request.PieceIds.Length > 100 ||
            request.PieceIds.Any(id => id <= 0) || request.PieceIds.Distinct().Count() != request.PieceIds.Length ||
            request.CampaignId <= 0 || string.IsNullOrWhiteSpace(request.PeriodCode))
            return BadRequest(new { message = "Informe peças, campanha e período válidos." });

        return Responder(await _checkout.SimularAsync(User, userId, request.PieceIds, request.CampaignId, request.PeriodCode, ct));
    }

    private IActionResult Responder(ResultadoCheckout resultado)
    {
        if (resultado.Json != null) return Content(resultado.Json, "application/json");
        return resultado.Corpo == null ? Unauthorized() : StatusCode(resultado.Status, resultado.Corpo);
    }

    private bool TryUser(out int id)
    {
        id = 0;
        return User.FindFirstValue("WlPerfil") == "Anunciante" &&
            int.TryParse(User.FindFirstValue("WlAnuncianteId"), out id);
    }

    public sealed class QuoteRequest
    {
        public int[] PieceIds { get; set; }
        public int CampaignId { get; set; }
        public string PeriodCode { get; set; }
    }

    public sealed class OrderRequest
    {
        public Guid QuoteId { get; set; }
        public bool TermsAccepted { get; set; }
        public string TermsVersion { get; set; }
    }
}
