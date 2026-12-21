using System;
using System.Data.Entity;
using System.Data.Entity.Infrastructure;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Logging;
using Veiculando.Data.Contexts;
using Veiculando.Domain.Entities.Pedidos;
using Veiculando.Domain.Enums;
using Veiculando.WhiteLabel.Api.Middleware;
using Veiculando.WhiteLabel.Api.Services;

namespace Veiculando.WhiteLabel.Api.Controllers;

/// <summary>
/// Minhas Campanhas do App (VEI-RD-45, 68e): painel, detalhe e edição de rascunho.
/// </summary>
/// <remarks>
/// <para>Quem enxerga o quê vem de <see cref="AppCampanhasEscopo"/>: o escopo da sessão
/// restrito ao mesmo conjunto de clientes do <c>GET /api/wl/app/clients</c>. Canceladas e
/// aprovadas aparecem como histórico.</para>
/// <para>Valores e contagens contam só itens desta exibidora (um pedido pode ter itens de várias
/// afiliadas) e saem do mesmo cálculo na lista e no detalhe, para os dois baterem.</para>
/// <para>Campanha fora do escopo dá 404, nunca 403: 403 confirmaria que ela existe.</para>
/// </remarks>
[ApiController]
[Route("api/wl/app/campaigns")]
[Authorize]
public sealed class AppCampaignsController : ControllerBase
{
    private const string MensagemSemKyc = "A aprovação do cadastro é necessária para ver suas campanhas.";
    private const string NaoEncontrada = "Campanha não encontrada.";

    private readonly VeiculandoDataContext _db;
    private readonly AppCampanhasEscopo _escopo;
    private readonly ProducaoCampanhaApp _producao;
    private readonly ITenantQueries _tenant;
    private readonly IWlPiPdfSource _piPdf;
    private readonly ILogger<AppCampaignsController> _logger;

    public AppCampaignsController(VeiculandoDataContext db, AppCampanhasEscopo escopo, ProducaoCampanhaApp producao,
        ITenantQueries tenant, IWlPiPdfSource piPdf, ILogger<AppCampaignsController> logger)
        => (_db, _escopo, _producao, _tenant, _piPdf, _logger) = (db, escopo, producao, tenant, piPdf, logger);

    /// <param name="clienteId">Cliente escolhido no gateway. Fora do conjunto da sessão → 404.</param>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] int? clienteId, CancellationToken ct)
    {
        if (!TryUser(out var userId)) return Unauthorized();
        var escopo = await _escopo.ResolverAsync(User, userId, MensagemSemKyc, ct);
        if (escopo.StatusErro.HasValue) return Erro(escopo);

        var campanhas = escopo.MinhasCampanhas;
        if (clienteId.HasValue)
        {
            if (!await escopo.Clientes.AnyAsync(id => id == clienteId.Value, ct))
                return NotFound(new { message = "Anunciante não encontrado." });
            campanhas = campanhas.Where(c => c.IdCliente == clienteId.Value);
        }

        var linhas = await campanhas
            .OrderByDescending(c => c.DataInicioPrevisto).ThenByDescending(c => c.Id)
            .Select(c => new
            {
                c.Id,
                c.Codigo,
                c.Nome,
                c.Status,
                c.DataInicioPrevisto,
                c.DataFimPrevisto,
                c.Verba,
                c.IdCliente,
                Cliente = c.Cliente.Nome,
                Cnpj = c.Cliente.Cnpj.Numero
            })
            .ToListAsync(ct);
        var itens = (await _escopo.ItensDaExibidoraAsync(campanhas, ct)).ToLookup(i => i.IdCampanha);

        return Ok(linhas.Select(c =>
        {
            var resumo = AppCampanhasEscopo.Resumir(itens[c.Id]);
            return new
            {
                codigo = c.Codigo,
                nome = c.Nome,
                status = StatusCampanha(c.Status),
                anunciante = new { id = c.IdCliente, nome = c.Cliente, cnpj = c.Cnpj },
                dataInicio = c.DataInicioPrevisto,
                dataFim = c.DataFimPrevisto,
                budgetTotal = c.Verba ?? 0m,
                pedidosConfirmados = resumo.PedidosConfirmados,
                pedidosPendentes = resumo.PedidosPendentes
            };
        }));
    }

    [HttpGet("{code}")]
    public async Task<IActionResult> Detail(string code, CancellationToken ct)
    {
        if (!TryUser(out var userId)) return Unauthorized();
        if (!CodigoValido(code)) return NotFound(new { message = NaoEncontrada });
        var escopo = await _escopo.ResolverAsync(User, userId, MensagemSemKyc, ct);
        if (escopo.StatusErro.HasValue) return Erro(escopo);

        var daCampanha = escopo.MinhasCampanhas.Where(c => c.Codigo == code);
        var campanha = await daCampanha
            .Select(c => new
            {
                c.Id,
                c.Codigo,
                c.Nome,
                c.Produto,
                c.Job,
                c.Status,
                c.DataInicioPrevisto,
                c.DataFimPrevisto,
                c.Verba,
                c.IdCliente,
                Cliente = c.Cliente.Nome,
                Cnpj = c.Cliente.Cnpj.Numero,
                Agencia = c.Agencia == null ? null : c.Agencia.Nome
            })
            .FirstOrDefaultAsync(ct);
        if (campanha == null) return NotFound(new { message = NaoEncontrada });

        var itens = await _escopo.ItensDaExibidoraAsync(daCampanha, ct);
        var resumo = AppCampanhasEscopo.Resumir(itens);
        var financeiro = AppCampanhasEscopo.Financeiro(itens);
        var criadaPelaSessao = await daCampanha.AnyAsync(escopo.CriadaPelaSessao, ct);
        // VEI-RD-190: PIs desta exibidora por pedido, para o botão "Baixar PI".
        var pisPorPedido = (await _tenant.PedidosInsercao
                .Where(pi => pi.Pedido.IdCampanha == campanha.Id && pi.StatusExibicao == StatusExibicaoEnum.Ativo)
                .Select(pi => new { pi.IdPedido, pi.Codigo })
                .ToListAsync(ct))
            .ToLookup(pi => pi.IdPedido, pi => pi.Codigo);

        return Ok(new
        {
            codigo = campanha.Codigo,
            nome = campanha.Nome,
            produto = campanha.Produto,
            job = campanha.Job,
            status = StatusCampanha(campanha.Status),
            anunciante = new { id = campanha.IdCliente, nome = campanha.Cliente, cnpj = campanha.Cnpj },
            agencia = campanha.Agencia,
            dataInicio = campanha.DataInicioPrevisto,
            dataFim = campanha.DataFimPrevisto,
            budgetTotal = campanha.Verba ?? 0m,
            pedidosConfirmados = resumo.PedidosConfirmados,
            pedidosPendentes = resumo.PedidosPendentes,
            verbaDisponivel = resumo.VerbaDisponivel(campanha.Verba),
            descontoNegociadoPercentual = financeiro.DescontoPercentual,
            comissaoAgencia = financeiro.Comissao,
            totalPecas = resumo.TotalPecas,
            pecasConfirmadas = resumo.PecasConfirmadas,
            pecasPendentes = resumo.PecasPendentes,
            pecasPublicadas = resumo.PecasPublicadas,
            // Relatório de Locais e Ver no Mapa ficam para depois (sem permissão no App ainda).
            podeVerRelatorio = false,
            // Rascunho criado pela própria sessão; pj não edita campanha que uma agência criou (PO, 09/11).
            podeEditar = criadaPelaSessao && AppCampanhasEscopo.Rascunho.Contains(campanha.Status),
            // VEI-RD-192: repetir um pedido em outros períodos, com os mesmos pontos.
            podeRepetirPedido = criadaPelaSessao && !RepeticaoPedido.StatusSemRepeticao.Contains(campanha.Status),
            pedidos = itens
                .GroupBy(i => i.IdPedido)
                .Select(g => g.First())
                .OrderBy(p => p.Estado).ThenBy(p => p.Cidade).ThenBy(p => p.InicioPeriodo)
                .Select(p =>
                {
                    var doPedido = itens.Where(i => i.IdPedido == p.IdPedido).ToList();
                    return new
                    {
                        estado = p.Estado,
                        cidade = p.Cidade,
                        codigo = p.CodigoPedido,
                        periodo = new { codigo = p.CodigoPeriodo, dataInicio = p.InicioPeriodo, dataFim = p.FimPeriodo },
                        status = StatusPedido(p.StatusPedido),
                        simulacao = p.StatusPedido == StatusPedidoEnum.Simulacao,
                        // VEI-SUP-60: a exibidora confirmou; falta a agência aprovar para nascer o PI.
                        podeAprovar = criadaPelaSessao && p.StatusPedido == StatusPedidoEnum.Confirmado,
                        pecas = doPedido.Count,
                        valor = doPedido.Sum(i => i.ValorBruto),
                        // O Core grava DataAtualizacao em UTC; o Kind faz o JSON sair com "Z".
                        ultimaAtualizacao = DateTime.SpecifyKind(p.AtualizacaoPedido, DateTimeKind.Utc),
                        pedidosInsercao = pisPorPedido[p.IdPedido].OrderBy(c => c).ToList(),
                        // VEI-SUP-79: quais pontos foram reservados, não só quantos.
                        itens = doPedido.OrderBy(i => i.Endereco).ThenBy(i => i.CodigoPeca).Select(i => new
                        {
                            codigo = i.CodigoPeca,
                            suporte = i.Suporte,
                            endereco = i.Endereco,
                            bairro = string.IsNullOrWhiteSpace(i.Bairro) ? null : i.Bairro.Trim(),
                            referencia = string.IsNullOrWhiteSpace(i.Referencia) ? null : i.Referencia.Trim(),
                            valor = i.ValorBruto
                        }).ToList()
                    };
                }),
            // Abas Arte Final e Produção ficam para o VEI-RD-71f (decisão P5): arrays vazios.
            motivos = Array.Empty<object>(),
            layouts = Array.Empty<object>(),
            producao = Array.Empty<object>(),
            checking = new
            {
                estado = campanha.Status == StatusCampanhaEnum.Veiculada ? "concluido"
                    : campanha.Status == StatusCampanhaEnum.Checking ? "parcial" : "indisponivel"
            }
        });
    }

    /// <summary>
    /// Pedido Detalhe (VEI-RD-69a/b/e, PRD §4.5.4): cabeçalho, quatro valores em R$, execução
    /// e itens. Valores somados só dos itens desta exibidora: o pedido do Core pode ter peças
    /// de outras, e os totais gravados nele as incluiriam.
    /// </summary>
    [HttpGet("{code}/pedidos/{pedido}")]
    public async Task<IActionResult> Pedido(string code, string pedido, CancellationToken ct)
    {
        if (!TryUser(out var userId)) return Unauthorized();
        if (!CodigoValido(code) || !CodigoValido(pedido)) return NotFound(new { message = NaoEncontrada });
        var escopo = await _escopo.ResolverAsync(User, userId, MensagemSemKyc, ct);
        if (escopo.StatusErro.HasValue) return Erro(escopo);

        var daCampanha = escopo.MinhasCampanhas.Where(c => c.Codigo == code);
        var campanha = await daCampanha
            .Select(c => new { c.Id, c.Codigo, c.Nome, Cliente = c.Cliente.Nome })
            .FirstOrDefaultAsync(ct);
        if (campanha == null) return NotFound(new { message = NaoEncontrada });

        var itens = await _db.PedidoItens.AsNoTracking()
            .Where(AppCampanhasEscopo.ItemDaExibidora(_tenant.AfiliadaId))
            .Where(i => i.Pedido.IdCampanha == campanha.Id && i.Pedido.Codigo == pedido
                        && !AppCampanhasEscopo.PedidosForaDoHistorico.Contains(i.Pedido.Status))
            .Select(i => new
            {
                i.Pedido.Status,
                Estado = i.Pedido.Cidade.Estado.Sigla,
                Cidade = i.Pedido.Cidade.Nome,
                CodigoPeriodo = i.Pedido.Periodo.Codigo,
                Inicio = i.Pedido.Periodo.DataInicio,
                Fim = i.Pedido.Periodo.DataFim,
                StatusItem = i.Status,
                CodigoPeca = i.Peca.Codigo,
                TemFoto = i.Peca.Foto.ArquivoNome != null && i.Peca.Foto.ArquivoNome != "",
                Suporte = i.Peca.Suporte.Nome,
                Logradouro = i.Peca.Local.Endereco.Logradouro,
                Numero = i.Peca.Local.Endereco.Numero,
                Bairro = i.Peca.Local.Endereco.Bairro,
                i.ValorTabela,
                i.DescontoNegociado,
                i.ValorDescontoNegociado,
                i.ValorBruto,
                i.ValorComissaoAgencia,
                i.ValorLiquidoAnunciante
            })
            .ToListAsync(ct);
        if (itens.Count == 0) return NotFound(new { message = "Pedido não encontrado nesta campanha." });

        var p = itens[0];
        var tabela = itens.Sum(i => i.ValorTabela);
        var desconto = itens.Sum(i => i.ValorDescontoNegociado);
        var bruto = itens.Sum(i => i.ValorBruto);
        var comissao = itens.Sum(i => i.ValorComissaoAgencia);
        // Bruto − comissão (PedidoItem.ValorLiquidoAnunciante). O ValorLiquidoVeiculacao do Core é o
        // repasse da exibidora e não pode aparecer para a agência (VEI-RD-69).
        var liquido = itens.Sum(i => i.ValorLiquidoAnunciante);
        static decimal Pct(decimal parte, decimal todo) => todo == 0 ? 0 : Math.Round(parte / todo * 100, 2);

        var confirmados = itens.Where(i => i.StatusItem is StatusPedidoItemEnum.Confirmado
            or StatusPedidoItemEnum.CheckingRecebido or StatusPedidoItemEnum.CheckingAprovado).ToList();
        var publicados = itens.Where(i => i.StatusItem == StatusPedidoItemEnum.CheckingAprovado).ToList();

        return Ok(new
        {
            codigo = pedido,
            status = StatusPedido(p.Status),
            simulacao = p.Status == StatusPedidoEnum.Simulacao,
            campanha = new { codigo = campanha.Codigo, nome = campanha.Nome },
            anunciante = campanha.Cliente,
            estado = p.Estado,
            cidade = p.Cidade,
            periodo = new { codigo = p.CodigoPeriodo, dataInicio = p.Inicio, dataFim = p.Fim },
            financeiro = new
            {
                valorTabela = tabela,
                descontoNegociado = desconto,
                descontoNegociadoPercentual = Pct(desconto, tabela),
                valorBruto = bruto,
                comissaoAgencia = comissao,
                comissaoAgenciaPercentual = Pct(comissao, bruto),
                valorLiquidoVeiculacao = liquido
            },
            execucao = new
            {
                budget = bruto,
                confirmadas = new { pecas = confirmados.Count, valor = confirmados.Sum(i => i.ValorBruto) },
                emAberto = new { pecas = itens.Count - confirmados.Count, valor = bruto - confirmados.Sum(i => i.ValorBruto) },
                publicadas = new { pecas = publicados.Count, valor = publicados.Sum(i => i.ValorBruto) }
            },
            itens = itens.OrderBy(i => i.Logradouro).ThenBy(i => i.CodigoPeca).Select(i => new
            {
                codigo = i.CodigoPeca,
                temFoto = i.TemFoto,
                suporte = i.Suporte,
                endereco = string.Join(", ", new[] { i.Logradouro, i.Numero }.Where(x => !string.IsNullOrWhiteSpace(x))),
                bairro = string.IsNullOrWhiteSpace(i.Bairro) ? null : i.Bairro.Trim(),
                periodo = i.CodigoPeriodo,
                status = i.StatusItem.ToString(),
                valorTabela = i.ValorTabela,
                desconto = i.ValorDescontoNegociado,
                descontoPercentual = i.DescontoNegociado,
                valorBruto = i.ValorBruto
            })
        });
    }

    /// <summary>
    /// Aba Produção (VEI-RD-165a): peças a produzir, por suporte e formato, só desta exibidora.
    /// </summary>
    /// <param name="filtro">1 aprovados (padrão); 2 aprovados e em andamento; 3 com simulações.</param>
    [HttpGet("{code}/producao")]
    public async Task<IActionResult> Producao(string code, [FromQuery] int filtro = 1, CancellationToken ct = default)
    {
        var (erro, campanha, _) = await CampanhaDaProducaoAsync(code, filtro, ct);
        if (erro != null) return erro;
        return Ok(await _producao.ListarAsync(campanha, filtro, ct));
    }

    /// <summary>PDF da aba Produção, gerado no BFF (o relatório do FileServer não recorta tenant).</summary>
    [HttpGet("{code}/producao/pdf")]
    public async Task<IActionResult> ProducaoPdf(string code, [FromQuery] int filtro = 1, CancellationToken ct = default)
    {
        var (erro, campanha, nome) = await CampanhaDaProducaoAsync(code, filtro, ct);
        if (erro != null) return erro;
        var linhas = await _producao.ListarAsync(campanha, filtro, ct);
        return File(ProducaoCampanhaApp.GerarPdf(code, nome, filtro, linhas), "application/pdf", $"Producao-{code}.pdf");
    }

    /// <summary>
    /// VEI-SUP-84: resumo da simulação (pontos, fotos e valores) dos pedidos informados, o mesmo PDF que
    /// segue por e-mail. Só pedidos da campanha no escopo da sessão e desta exibidora.
    /// </summary>
    [HttpGet("{code}/resumo/pdf")]
    public async Task<IActionResult> ResumoPdf(string code, [FromQuery] string pedidos,
        [FromServices] ResumoSimulacao resumoSimulacao, CancellationToken ct)
    {
        if (!TryUser(out var userId)) return Unauthorized();
        var codigos = (pedidos ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!CodigoValido(code) || codigos.Length == 0 || codigos.Length > ResumoSimulacao.MaximoPedidos || codigos.Any(c => c.Length > 50))
            return NotFound(new { message = NaoEncontrada });
        var escopo = await _escopo.ResolverAsync(User, userId, MensagemSemKyc, ct);
        if (escopo.StatusErro.HasValue) return Erro(escopo);

        var idCampanha = await escopo.MinhasCampanhas.Where(c => c.Codigo == code).Select(c => (int?)c.Id).FirstOrDefaultAsync(ct);
        if (idCampanha == null) return NotFound(new { message = NaoEncontrada });
        var resumo = await resumoSimulacao.MontarAsync(idCampanha.Value, codigos, ct);
        if (resumo == null) return NotFound(new { message = "Pedido não encontrado." });

        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(ResumoSimulacao.GerarPdf(resumo), "application/pdf", ResumoSimulacao.NomeArquivo(resumo));
    }

    /// <summary>
    /// VEI-RD-190: PDF do pedido de inserção da campanha, o mesmo que a exibidora baixa no painel.
    /// </summary>
    /// <remarks>
    /// Campanha fora do escopo da sessão ou PI que não é desta campanha e desta exibidora → 404,
    /// <b>antes</b> de chamar o FileServer, que entregaria o arquivo sem perguntar de quem é.
    /// </remarks>
    [HttpGet("{code}/pis/{pi}/pdf")]
    public async Task<IActionResult> PiPdf(string code, string pi, CancellationToken ct)
    {
        if (!TryUser(out var userId)) return Unauthorized();
        if (!CodigoValido(code) || string.IsNullOrWhiteSpace(pi) || pi.Length > 60)
            return NotFound(new { message = NaoEncontrada });
        var escopo = await _escopo.ResolverAsync(User, userId, MensagemSemKyc, ct);
        if (escopo.StatusErro.HasValue) return Erro(escopo);

        var idCampanha = await escopo.MinhasCampanhas.Where(c => c.Codigo == code).Select(c => (int?)c.Id).FirstOrDefaultAsync(ct);
        if (idCampanha == null) return NotFound(new { message = NaoEncontrada });
        var daCampanha = await _tenant.PedidosInsercao.AnyAsync(x =>
            x.Codigo == pi && x.Pedido.IdCampanha == idCampanha.Value && x.StatusExibicao == StatusExibicaoEnum.Ativo, ct);
        if (!daCampanha) return NotFound(new { message = "Pedido de inserção não encontrado." });

        WlPiPdf? pdf;
        try
        {
            pdf = await _piPdf.ObterAsync(pi, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogError(ex, "Falha ao obter o PDF da PI {Codigo} na origem (App).", pi);
            return StatusCode(502, new { message = "Não foi possível gerar o PDF deste pedido agora. Tente novamente." });
        }
        if (pdf == null) return NotFound(new { message = "PDF do pedido de inserção não encontrado." });

        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(pdf.Conteudo, pdf.ContentType, pdf.NomeArquivo);
    }

    private async Task<(IActionResult Erro, IQueryable<Domain.Entities.Campanha> Campanha, string Nome)> CampanhaDaProducaoAsync(
        string code, int filtro, CancellationToken ct)
    {
        if (!TryUser(out var userId)) return (Unauthorized(), null, null);
        if (!CodigoValido(code)) return (NotFound(new { message = NaoEncontrada }), null, null);
        if (!ProducaoCampanhaApp.Filtros.ContainsKey(filtro))
            return (BadRequest(new { message = "Filtro de status inválido. Use 1, 2 ou 3." }), null, null);
        var escopo = await _escopo.ResolverAsync(User, userId, MensagemSemKyc, ct);
        if (escopo.StatusErro.HasValue) return (Erro(escopo), null, null);

        var daCampanha = escopo.MinhasCampanhas.Where(c => c.Codigo == code);
        var nome = await daCampanha.Select(c => c.Nome).FirstOrDefaultAsync(ct);
        return nome == null ? (NotFound(new { message = NaoEncontrada }), null, null) : (null, daCampanha, nome);
    }

    /// <summary>
    /// Edita uma campanha em rascunho (VEI-RD-68e). Ordem fixa: fora do escopo → 404; pj em
    /// campanha de agência → 403; fora de rascunho → 409; dados inválidos → 400. O cliente não muda.
    /// </summary>
    [HttpPut("{code}")]
    [EnableRateLimiting(Startup.RateLimitEscrita)]
    public async Task<IActionResult> Update(string code, [FromBody] CampanhaAppRequest request, CancellationToken ct)
    {
        if (!TryUser(out var userId)) return Unauthorized();
        if (!CodigoValido(code)) return NotFound(new { message = NaoEncontrada });
        var escopo = await _escopo.ResolverAsync(User, userId, MensagemSemKyc, ct);
        if (escopo.StatusErro.HasValue) return Erro(escopo);

        var daCampanha = escopo.MinhasCampanhas.Where(c => c.Codigo == code);
        var alvo = await daCampanha.Select(c => new { c.Id, c.Status }).FirstOrDefaultAsync(ct);
        if (alvo == null) return NotFound(new { message = NaoEncontrada });
        if (!await daCampanha.AnyAsync(escopo.CriadaPelaSessao, ct))
            return StatusCode(403, new { message = "Esta campanha foi criada por uma agência e só ela pode editá-la." });
        if (!AppCampanhasEscopo.Rascunho.Contains(alvo.Status))
            return Conflict(new { message = "Só é possível editar campanha em rascunho." });

        var itens = await _escopo.ItensDaExibidoraAsync(daCampanha, ct);
        var resumo = AppCampanhasEscopo.Resumir(itens);
        var comprometidos = itens.Where(i => i.StatusPedido != StatusPedidoEnum.Simulacao).ToList();
        var details = CampanhaAppValidacao.Validar(request, new CampanhaAppValidacao.Comprometido(
            resumo.Comprometido,
            comprometidos.Count == 0 ? null : comprometidos.Min(i => i.InicioPeriodo),
            comprometidos.Count == 0 ? null : comprometidos.Max(i => i.FimPeriodo)));
        if (details.Count > 0) return CampanhaAppValidacao.Erro(CampanhaAppValidacao.Mensagem, details);

        // Edição pelo Campanha.Update do Core (público desde o VEI-RD-164), não pelo
        // CampanhaCadastroHandler: ele exige a permissão legada CriarCampanha e Cliente aprovado,
        // que o WhiteLabel não garante. O responsável continua o
        // mesmo: o escopo já garantiu que é a identidade desta sessão. O cliente não muda.
        var campanha = await _db.Campanhas
            .Include(c => c.Cliente)
            .Include(c => c.AnuncianteResponsavel.Agencia)
            .SingleAsync(c => c.Id == alvo.Id, ct);
        campanha.Update(campanha.AnuncianteResponsavel, request.Name.Trim(), request.Product.Trim(),
            string.IsNullOrWhiteSpace(request.Job) ? null : request.Job.Trim(),
            request.StartDate.Date, request.EndDate.Date, request.Budget);
        if (!campanha.IsValid())
            return CampanhaAppValidacao.Erro(CampanhaAppValidacao.Mensagem, campanha.Notifications.Select(n => n.Message));
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new { message = "A campanha foi alterada por outra pessoa. Recarregue e tente de novo." });
        }

        return Ok(new { codigo = campanha.Codigo, nome = campanha.Nome });
    }

    /// <summary>
    /// Aprova o pedido que a exibidora confirmou e gera o PI (VEI-SUP-60). É o
    /// "assinar PI" da agência do Veiculando.Web, que o App não tinha: sem ele a campanha
    /// ficava em rascunho e a exibidora nunca via o pedido de inserção.
    /// </summary>
    /// <remarks>
    /// <para>Mesmos passos do <c>PedidoCadastroHandler.Handle(PedidoAssinarPICommand)</c> do Core:
    /// <c>Pedido.AssinarPIAgencia</c>, <c>Campanha.AtualizaStatusAssinatura</c>,
    /// <c>PedidoInsercao.GerarPedidosDeInsercao</c> e a grade de disponibilidade em Autorizada.</para>
    /// <para>Fica de fora a permissão legada <c>FinaceiroAprovador</c>, que nenhum responsável
    /// comercial do WhiteLabel recebe (o mesmo motivo de a edição não usar o <c>CampanhaCadastroHandler</c>): quem
    /// pode aprovar é decidido pelo escopo da sessão e por ser o responsável do pedido.
    /// O e-mail do Core para a exibidora também fica de fora: o PI aparece no painel.</para>
    /// <para>Ordem: fora do escopo → 404; campanha de outro responsável → 403; fora de Confirmado ou com
    /// itens de outra exibidora → 409.</para>
    /// </remarks>
    [HttpPost("{code}/pedidos/{pedido}/aprovar")]
    [EnableRateLimiting(Startup.RateLimitEscrita)]
    public async Task<IActionResult> Aprovar(string code, string pedido, CancellationToken ct)
    {
        if (!TryUser(out var userId)) return Unauthorized();
        if (!CodigoValido(code) || !CodigoValido(pedido)) return NotFound(new { message = NaoEncontrada });
        var escopo = await _escopo.ResolverAsync(User, userId, MensagemSemKyc, ct);
        if (escopo.StatusErro.HasValue) return Erro(escopo);

        var daCampanha = escopo.MinhasCampanhas.Where(c => c.Codigo == code);
        var idCampanha = await daCampanha.Select(c => (int?)c.Id).FirstOrDefaultAsync(ct);
        if (idCampanha == null) return NotFound(new { message = NaoEncontrada });
        // Quem aprova é o responsável comercial da campanha (o mesmo que o checkout grava no
        // pedido); um pj que só enxerga a campanha de uma agência não aprova por ela.
        if (!await daCampanha.AnyAsync(escopo.CriadaPelaSessao, ct))
            return StatusCode(403, new { message = "Só quem fez o pedido pode aprová-lo." });

        var alvo = await _db.Pedidos
            .Include(p => p.Itens.Select(i => i.Peca.Local.Afiliada))
            .Include(p => p.Itens.Select(i => i.Insercao))
            .Include(p => p.Campanha.Pedidos)
            .Include(p => p.Campanha.AnuncianteResponsavel)
            .SingleOrDefaultAsync(p => p.Codigo == pedido && p.IdCampanha == idCampanha.Value, ct);
        if (alvo == null) return NotFound(new { message = "Pedido não encontrado." });
        if (alvo.IdUsuarioAnunciante != alvo.Campanha.IdUsuarioAnunciante)
            return StatusCode(403, new { message = "Só quem fez o pedido pode aprová-lo." });
        if (alvo.Status != StatusPedidoEnum.Confirmado)
            return Conflict(new { message = "Este pedido não pode mais ser aprovado." });
        if (alvo.Itens.Any(i => i.Peca.Local.IdAfiliada != _tenant.AfiliadaId))
            return Conflict(new { message = "Este pedido tem peças de outra exibidora e não pode ser aprovado por aqui." });

        alvo.AssinarPIAgencia(alvo.Campanha.AnuncianteResponsavel);
        CampanhaAssinaturaCore.AtualizarStatus(alvo.Campanha);
        var pis = PedidoInsercao.GerarPedidosDeInsercao(alvo);

        foreach (var item in pis.SelectMany(pi => pi.Itens.Select(i => (pi, i.PedidoItem))))
        {
            // FirstOrDefault como o RetornaPorPecaPeriodo do Core: linha duplicada não derruba a aprovação.
            var status = await _db.PecaPeriodoStatus.FirstOrDefaultAsync(s =>
                s.IdPeca == item.PedidoItem.IdPeca && s.IdPeriodo == item.PedidoItem.IdPeriodo, ct);
            status?.SetStatusAutorizada(item.pi);
        }
        _db.PedidosInsercao.AddRange(pis);

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new { message = "O pedido foi alterado por outra pessoa. Recarregue e tente de novo." });
        }

        return Ok(new { codigo = alvo.Codigo, status = StatusPedido(alvo.Status), pedidosInsercao = pis.Select(pi => pi.Codigo) });
    }

    /// <summary>Status do Core para o badge do PRD §4.5.2 (mais "cancelada", que o PRD não cobre).</summary>
    internal static string StatusCampanha(StatusCampanhaEnum status) => status switch
    {
        StatusCampanhaEnum.Cancelada => "cancelada",
        StatusCampanhaEnum.Confirmada or StatusCampanhaEnum.Autorizada or StatusCampanhaEnum.Aprovada => "aguardando_producao",
        StatusCampanhaEnum.Checking => "em_exibicao",
        StatusCampanhaEnum.Veiculada => "concluida",
        _ => "rascunho"
    };

    internal static string StatusPedido(StatusPedidoEnum status) => status switch
    {
        StatusPedidoEnum.Solicitado => "Solicitado",
        StatusPedidoEnum.Confirmado => "Confirmado",
        StatusPedidoEnum.ItensIndisponiveis => "Itens indisponíveis",
        StatusPedidoEnum.Aprovado => "Aprovado",
        StatusPedidoEnum.Checking => "Em checking",
        StatusPedidoEnum.Veiculado => "Veiculado",
        StatusPedidoEnum.Finalizado => "Finalizado",
        StatusPedidoEnum.Simulacao => "Simulação",
        _ => status.ToString()
    };

    private static bool CodigoValido(string code) => !string.IsNullOrWhiteSpace(code) && code.Length <= 50;

    private IActionResult Erro(EscopoCampanhasApp escopo) => escopo.StatusErro == 401
        ? Unauthorized()
        : StatusCode(escopo.StatusErro!.Value, new { message = escopo.MensagemErro });

    private bool TryUser(out int id)
    {
        id = 0;
        return User.FindFirstValue("WlPerfil") == "Anunciante" &&
               int.TryParse(User.FindFirstValue("WlAnuncianteId"), out id);
    }
}

/// <summary>
/// Carteira autorizada da sessão do App (VEI-RD-67e): quem o gateway de Minhas Campanhas e o
/// modal de campanha oferecem. É o mesmo conjunto que filtra as campanhas.
/// </summary>
[ApiController]
[Route("api/wl/app/clients")]
[Authorize]
public sealed class AppClientsController : ControllerBase
{
    private readonly VeiculandoDataContext _db;
    private readonly AppCampanhasEscopo _escopo;
    private readonly ITenantQueries _tenant;

    public AppClientsController(VeiculandoDataContext db, AppCampanhasEscopo escopo, ITenantQueries tenant)
        => (_db, _escopo, _tenant) = (db, escopo, tenant);

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        if (User.FindFirstValue("WlPerfil") != "Anunciante" ||
            !int.TryParse(User.FindFirstValue("WlAnuncianteId"), out var userId))
            return Unauthorized();
        var escopo = await _escopo.ResolverAsync(User, userId,
            "A aprovação do cadastro é necessária para ver seus anunciantes.", ct);
        if (escopo.StatusErro.HasValue)
            return escopo.StatusErro == 401
                ? Unauthorized()
                : StatusCode(escopo.StatusErro.Value, new { message = escopo.MensagemErro });

        // VEI-RD-194a: o card do gateway mostra o logo e as campanhas ativas. LogoUrl é calculado
        // na entidade (URL do blob), por isso a lista é materializada antes de projetar.
        var entidades = await _db.Clientes.AsNoTracking()
            .Where(c => escopo.Clientes.Contains(c.Id))
            .OrderBy(c => c.Nome)
            .ToListAsync(ct);
        var ativas = await escopo.MinhasCampanhas
            .Where(c => c.Status != StatusCampanhaEnum.Cancelada && c.Status != StatusCampanhaEnum.Veiculada)
            .GroupBy(c => c.IdCliente)
            .Select(g => new { IdCliente = g.Key, Total = g.Count() })
            .ToDictionaryAsync(g => g.IdCliente, g => g.Total, ct);
        var clientes = entidades.Select(c => new
        {
            id = c.Id,
            nome = c.Nome,
            cnpj = c.Cnpj?.Numero,
            logoUrl = string.IsNullOrEmpty(c.LogoUrl) ? null : c.LogoUrl,
            campanhasAtivas = ativas.TryGetValue(c.Id, out var total) ? total : 0
        }).ToList();

        return Ok(new
        {
            perfil = escopo.Perfil,
            // VEI-RD-67d: só a agência adiciona anunciante (AppAnunciantesController).
            podeAdicionarAnunciante = escopo.Perfil == "agencia",
            clientes
        });
    }
    /// <summary>
    /// VEI-RD-195: Detalhes do Anunciante (Figma). Só cliente da carteira vigente da sessão; fora
    /// dela é 404, como a campanha. Para a agência, KYC, vínculo e histórico vêm do pedido de
    /// representação mais recente dela para o cliente; sem pedido (vínculo antigo do Core),
    /// o vínculo vem do contrato da agência com o cliente.
    /// </summary>
    [HttpGet("{id:int}")]
    public async Task<IActionResult> Detalhe(int id, CancellationToken ct)
    {
        if (User.FindFirstValue("WlPerfil") != "Anunciante" ||
            !int.TryParse(User.FindFirstValue("WlAnuncianteId"), out var userId))
            return Unauthorized();
        var escopo = await _escopo.ResolverAsync(User, userId,
            "A aprovação do cadastro é necessária para ver seus anunciantes.", ct);
        if (escopo.StatusErro.HasValue)
            return escopo.StatusErro == 401
                ? Unauthorized()
                : StatusCode(escopo.StatusErro.Value, new { message = escopo.MensagemErro });
        if (!await escopo.Clientes.AnyAsync(c => c == id, ct))
            return NotFound(new { message = "Anunciante não encontrado na sua carteira." });

        var cliente = await _db.Clientes.AsNoTracking().SingleAsync(c => c.Id == id, ct);
        var ativas = await escopo.MinhasCampanhas
            .CountAsync(c => c.IdCliente == id && c.Status != StatusCampanhaEnum.Cancelada && c.Status != StatusCampanhaEnum.Veiculada, ct);

        var agenciaId = escopo.Perfil == "anunciante_direto" ? null : escopo.Comprador?.AgenciaId;
        var representacao = agenciaId == null ? null : await _db.WlRepresentacoes.AsNoTracking()
            .Where(r => r.AfiliadaId == _tenant.AfiliadaId && r.AgenciaId == agenciaId && r.ClienteId == id)
            .OrderByDescending(r => r.AtualizadoEm)
            .Select(r => new
            {
                r.Status, r.ComissaoAgencia, r.InicioContrato, r.FimContrato, r.AnalisadoEm, r.CriadoEm,
                documentos = r.Documentos.Where(d => d.Ativo).OrderBy(d => d.EnviadoEm)
                    .Select(d => new { d.Tipo, d.Nome, d.EnviadoEm }),
                historico = r.Historico.OrderByDescending(e => e.Em)
                    .Select(e => new { e.Evento, e.StatusPara, e.Motivo, e.Em })
            })
            .FirstOrDefaultAsync(ct);
        var contrato = agenciaId == null || representacao != null ? null : await _db.AgenciaClientes.AsNoTracking()
            .Where(AppCampanhasEscopo.AgenciaClienteVigente(agenciaId.Value, DateTime.UtcNow))
            .Where(l => l.IdCliente == id)
            .OrderByDescending(l => l.DataExpiracaoContrato)
            .Select(l => new { l.ComissaoAgencia, l.DataInicioContrato, l.DataExpiracaoContrato })
            .FirstOrDefaultAsync(ct);

        static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);
        return Ok(new
        {
            id = cliente.Id,
            nome = cliente.Nome,
            razaoSocial = cliente.RazaoSocial,
            cnpj = CarteiraProspeccao.Digitos(cliente.Cnpj?.Numero),
            cidade = string.IsNullOrWhiteSpace(cliente.Cidade) ? null : cliente.Cidade.Trim(),
            uf = string.IsNullOrWhiteSpace(cliente.Uf) ? null : cliente.Uf.Trim(),
            logoUrl = string.IsNullOrEmpty(cliente.LogoUrl) ? null : cliente.LogoUrl,
            campanhasAtivas = ativas,
            // Na carteira vigente o cadastro está aprovado; o pedido diz quando e com quais documentos.
            kyc = new
            {
                status = representacao?.Status.ToString() ?? "Aprovado",
                analisadoEm = representacao?.AnalisadoEm is DateTime a ? Utc(a) : (DateTime?)null,
                documentos = representacao?.documentos.Select(d => new { tipo = d.Tipo, nome = d.Nome, enviadoEm = Utc(d.EnviadoEm) })
                    ?? Enumerable.Empty<object>()
            },
            // Comissão sempre em percentual (12 = 12%): o pedido guarda assim; o contrato do Core, em fração.
            // Anunciante direto não tem vínculo com agência.
            vinculo = representacao != null
                ? new { comissaoAgencia = (decimal?)representacao.ComissaoAgencia, inicio = (DateTime?)Utc(representacao.InicioContrato), fim = (DateTime?)Utc(representacao.FimContrato) }
                : contrato != null
                    ? new { comissaoAgencia = (decimal?)(contrato.ComissaoAgencia * 100m), inicio = (DateTime?)Utc(contrato.DataInicioContrato), fim = (DateTime?)Utc(contrato.DataExpiracaoContrato) }
                    : null,
            historico = representacao?.historico.Select(e => new
                {
                    evento = e.Evento.ToString(), status = e.StatusPara.ToString(), motivo = e.Motivo, em = Utc(e.Em)
                }) ?? Enumerable.Empty<object>()
        });
    }
}
