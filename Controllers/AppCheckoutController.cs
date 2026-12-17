using System;
using System.Data.Entity;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Logging;
using Veiculando.Domain.Entities.WhiteLabel;
using Veiculando.Domain.Enums;
using Veiculando.WhiteLabel.Api.Middleware;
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
    private readonly ResumoSimulacao _resumo;
    private readonly IWlAppEmailSender _email;
    private readonly ITenantQueries _tenant;
    private readonly ILogger<AppCheckoutController> _logger;

    public AppCheckoutController(CheckoutPedidos checkout, ResumoSimulacao resumo, IWlAppEmailSender email,
        ITenantQueries tenant, ILogger<AppCheckoutController> logger)
    {
        _checkout = checkout;
        _resumo = resumo;
        _email = email;
        _tenant = tenant;
        _logger = logger;
    }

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

        var resultado = await _checkout.SimularAsync(User, userId, request.PieceIds, request.CampaignId, request.PeriodCode, ct);
        if (resultado.Status != 200 || resultado.Corpo == null) return Responder(resultado);

        // VEI-SUP-84: o resumo vai por e-mail; se o envio falhar, a simulação continua salva.
        var corpo = System.Text.Json.JsonSerializer.SerializeToElement(resultado.Corpo);
        var pedidos = corpo.GetProperty("orders").EnumerateArray().Select(o => o.GetProperty("code").GetString()).ToArray();
        var enviadoPara = await EnviarResumoAsync(userId, corpo.GetProperty("campaignId").GetInt32(), pedidos, ct);
        var resposta = System.Text.Json.JsonSerializer.Deserialize<System.Collections.Generic.Dictionary<string, object>>(corpo.GetRawText());
        resposta["resumoEnviadoPara"] = enviadoPara;
        return Ok(resposta);
    }

    /// <summary>E-mail da sessão (na Prospecção, o da vendedora, nunca o da conta da casa) ou null se não saiu.</summary>
    private async Task<string> EnviarResumoAsync(int userId, int idCampanha, string[] pedidos, CancellationToken ct)
    {
        try
        {
            string email;
            if (User.FindFirstValue("Prospeccao") == "true")
            {
                // Na Prospecção o JWT é da conta da casa; quem usa o App é a vendedora que abriu a sessão.
                if (!Guid.TryParseExact(User.FindFirstValue("jti"), "N", out var sessaoId)) return null;
                var operadorId = await _tenant.ProspeccaoEventos.AsNoTracking()
                    .Where(e => e.AppSessaoId == sessaoId && e.Evento == WlProspeccaoEventoTipo.Resgatada)
                    .Select(e => (int?)e.OperadorId).FirstOrDefaultAsync(ct);
                if (operadorId == null) return null;
                email = await _tenant.Usuarios.Where(u => u.Id == operadorId.Value).Select(u => u.Email.Endereco).FirstOrDefaultAsync(ct);
            }
            else
            {
                email = await _tenant.UsuariosAnunciante.AsNoTracking()
                    .Where(u => u.Id == userId && u.StatusExibicao == StatusExibicaoEnum.Ativo)
                    .Select(u => u.Email.Endereco).FirstOrDefaultAsync(ct);
            }
            if (string.IsNullOrWhiteSpace(email)) return null;

            var resumo = await _resumo.MontarAsync(idCampanha, pedidos, ct);
            if (resumo == null) return null;
            await _email.ResumoSimulacaoAsync(email, resumo.Marca, resumo.CampanhaNome ?? resumo.CampanhaCodigo,
                ResumoSimulacao.GerarPdf(resumo), ResumoSimulacao.NomeArquivo(resumo), ct);
            return email;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogError(ex, "WL_RESUMO_SIMULACAO_EMAIL_FALHOU tenant={Tenant} campanha={Campanha}", _tenant.AfiliadaId, idCampanha);
            return null;
        }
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
