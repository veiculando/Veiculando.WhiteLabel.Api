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
/// Repetir um pedido da campanha em outros períodos (VEI-RD-192). As regras ficam em
/// <see cref="RepeticaoPedido"/>; aqui só a entrada e a resposta HTTP.
/// </summary>
[ApiController]
[Route("api/wl/app/campaigns/{code}/pedidos/{pedido}/repeticao")]
[Authorize]
public sealed class AppRepeticaoPedidoController : ControllerBase
{
    private readonly RepeticaoPedido _repeticao;

    public AppRepeticaoPedidoController(RepeticaoPedido repeticao) => _repeticao = repeticao;

    [HttpGet]
    public async Task<IActionResult> Consultar(string code, string pedido, CancellationToken ct)
    {
        if (!TryUser(out var userId)) return Unauthorized();
        if (!CodigosValidos(code, pedido)) return NotFound(new { message = "Pedido não encontrado." });
        return Responder(await _repeticao.ConsultarAsync(User, userId, code, pedido, ct));
    }

    [HttpPost("cotacao")]
    [EnableRateLimiting(Startup.RateLimitEscrita)]
    public async Task<IActionResult> Cotar(string code, string pedido, [FromBody] CotacaoRequest request, CancellationToken ct)
    {
        if (!TryUser(out var userId)) return Unauthorized();
        if (!CodigosValidos(code, pedido)) return NotFound(new { message = "Pedido não encontrado." });
        if (request?.Periodos == null || request.Periodos.Length == 0 || request.Periodos.Length > RepeticaoPedido.MaximoPeriodos ||
            request.Periodos.Any(string.IsNullOrWhiteSpace) ||
            request.Periodos.Distinct(StringComparer.OrdinalIgnoreCase).Count() != request.Periodos.Length)
            return BadRequest(new { message = $"Informe de 1 a {RepeticaoPedido.MaximoPeriodos} períodos, sem repetir." });
        return Responder(await _repeticao.CotarAsync(User, userId, code, pedido, request.Periodos, ct));
    }

    /// <summary>
    /// Responde 200 com o resultado de cada período, mesmo quando algum falha: quem chama precisa ler
    /// <c>confirmados</c> e <c>resultados</c>.
    /// </summary>
    [HttpPost]
    [EnableRateLimiting(Startup.RateLimitEscrita)]
    public async Task<IActionResult> Confirmar(string code, string pedido, [FromBody] ConfirmacaoRequest request, CancellationToken ct)
    {
        if (!TryUser(out var userId)) return Unauthorized();
        if (!CodigosValidos(code, pedido)) return NotFound(new { message = "Pedido não encontrado." });
        if (request?.QuoteIds == null || request.QuoteIds.Length == 0 || request.QuoteIds.Length > RepeticaoPedido.MaximoPeriodos ||
            request.QuoteIds.Contains(Guid.Empty) || request.QuoteIds.Distinct().Count() != request.QuoteIds.Length ||
            !request.TermsAccepted || string.IsNullOrWhiteSpace(request.TermsVersion) || request.TermsVersion.Length > 40 ||
            !Request.Headers.TryGetValue("Idempotency-Key", out var chave) ||
            chave.Count != 1 || string.IsNullOrWhiteSpace(chave[0]) || chave[0].Length > 128)
            return BadRequest(new { message = "Informe cotações, aceite dos termos e chave de idempotência." });
        return Responder(await _repeticao.ConfirmarAsync(User, userId, code, pedido, request.QuoteIds, request.TermsVersion, chave[0], ct));
    }

    private static bool CodigosValidos(params string[] codigos) =>
        codigos.All(c => !string.IsNullOrWhiteSpace(c) && c.Length <= 50);

    private IActionResult Responder(ResultadoCheckout resultado) =>
        resultado.Corpo == null ? Unauthorized() : StatusCode(resultado.Status, resultado.Corpo);

    private bool TryUser(out int id)
    {
        id = 0;
        return User.FindFirstValue("WlPerfil") == "Anunciante" &&
            int.TryParse(User.FindFirstValue("WlAnuncianteId"), out id);
    }

    public sealed class CotacaoRequest
    {
        public string[] Periodos { get; set; }
    }

    public sealed class ConfirmacaoRequest
    {
        public Guid[] QuoteIds { get; set; }
        public bool TermsAccepted { get; set; }
        public string TermsVersion { get; set; }
    }
}
