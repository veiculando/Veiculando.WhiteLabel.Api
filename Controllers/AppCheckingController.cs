using System;
using System.Data.Entity;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Veiculando.WhiteLabel.Api.Services;

namespace Veiculando.WhiteLabel.Api.Controllers;

/// <summary>
/// VEI-RD-199: aba Checking do Detalhe da Campanha no App. Campanha fora do escopo da sessão → 404,
/// como no resto de Minhas Campanhas. Só itens e fotos aprovadas desta exibidora (ver <see cref="CheckingApp"/>).
/// </summary>
[ApiController]
[Route("api/wl/app/campaigns/{code}/checking")]
[Authorize]
public sealed class AppCheckingController : ControllerBase
{
    private const string NaoEncontrada = "Campanha não encontrada.";
    private readonly AppCampanhasEscopo _escopo;
    private readonly CheckingApp _checking;

    public AppCheckingController(AppCampanhasEscopo escopo, CheckingApp checking) => (_escopo, _checking) = (escopo, checking);

    [HttpGet]
    public async Task<IActionResult> Get(string code, CancellationToken ct)
    {
        var (id, erro) = await CampanhaAsync(code, ct);
        if (erro != null) return erro;
        var c = await _checking.MontarAsync(id, ct);
        return Ok(new
        {
            comprovadas = c.Comprovadas,
            total = c.Pecas.Count,
            pecas = c.Pecas.Select(p => new
            {
                idPedidoItem = p.IdPedidoItem, codigo = p.Codigo, suporte = p.Suporte, endereco = p.Endereco, bairro = p.Bairro,
                cidade = p.Cidade, pedido = p.Pedido, inicio = p.Inicio, fim = p.Fim,
                fotos = p.Fotos.Select(f => new { id = f.Id, enviadaEm = f.EnviadaEm })
            })
        });
    }

    [HttpGet("fotos/{fotoId:int}")]
    public async Task<IActionResult> Foto(string code, int fotoId, CancellationToken ct)
    {
        var (id, erro) = await CampanhaAsync(code, ct);
        if (erro != null) return erro;
        var imagem = await _checking.FotoAsync(id, fotoId, ct);
        if (imagem == null) return NotFound(new { message = "Foto não encontrada." });
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(imagem.Conteudo, imagem.ContentType);
    }

    [HttpGet("pdf")]
    public async Task<IActionResult> Pdf(string code, CancellationToken ct)
    {
        var (id, erro) = await CampanhaAsync(code, ct);
        if (erro != null) return erro;
        var c = await _checking.MontarAsync(id, ct);
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(await _checking.GerarPdfAsync(id, c, ct), "application/pdf", CheckingApp.NomeArquivo(c));
    }

    private async Task<(int Id, IActionResult Erro)> CampanhaAsync(string code, CancellationToken ct)
    {
        if (User.FindFirstValue("WlPerfil") != "Anunciante" ||
            !int.TryParse(User.FindFirstValue("WlAnuncianteId"), out var userId))
            return (0, Unauthorized());
        if (string.IsNullOrWhiteSpace(code) || code.Length > 50) return (0, NotFound(new { message = NaoEncontrada }));
        var escopo = await _escopo.ResolverAsync(User, userId, "A aprovação do cadastro é necessária para ver suas campanhas.", ct);
        if (escopo.StatusErro.HasValue)
            return (0, escopo.StatusErro == 401 ? Unauthorized() : StatusCode(escopo.StatusErro.Value, new { message = escopo.MensagemErro }));
        var id = await escopo.MinhasCampanhas.Where(c => c.Codigo == code).Select(c => (int?)c.Id).FirstOrDefaultAsync(ct);
        return id == null ? (0, NotFound(new { message = NaoEncontrada })) : (id.Value, null);
    }
}
