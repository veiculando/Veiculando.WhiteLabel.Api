using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Veiculando.Data.Contexts;
using Veiculando.Domain.Entities;
using Veiculando.Domain.Entities.Pedidos;
using Veiculando.Domain.Enums;
using Veiculando.WhiteLabel.Api.Middleware;

namespace Veiculando.WhiteLabel.Api.Services;

/// <summary>
/// Repete um pedido da campanha em outros períodos, com os mesmos pontos (VEI-RD-192).
/// </summary>
/// <remarks>
/// <para>Cotar e fechar são os do <see cref="CheckoutPedidos"/>, um período por vez: preço da tabela de
/// cada período, um pedido por campanha, cidade e período, e uma transação para cada um. Um período que
/// falha não desfaz os outros.</para>
/// <para>Ponto ocupado, inativo ou de outra periodicidade fica de fora do período e é informado.</para>
/// </remarks>
public sealed class RepeticaoPedido
{
    public const int MaximoPeriodos = 26;
    private const string MensagemSemKyc = "O cadastro deve estar aprovado para repetir o pedido.";
    private const string MensagemFalha = "Não foi possível criar o pedido deste período. Tente novamente.";

    /// <summary>
    /// Pedido novo devolve a campanha para PedidoEmAberto (<c>Campanha.AdicionarPedido</c>): uma campanha
    /// em exibição ou concluída viraria rascunho. Cancelada e Aprovada o checkout já recusa.
    /// </summary>
    public static readonly StatusCampanhaEnum[] StatusSemRepeticao =
    {
        StatusCampanhaEnum.Cancelada, StatusCampanhaEnum.Aprovada, StatusCampanhaEnum.Checking,
        StatusCampanhaEnum.Veiculada
    };

    private readonly VeiculandoDataContext _db;
    private readonly ITenantQueries _tenant;
    private readonly AppCampanhasEscopo _escopo;
    private readonly CheckoutPedidos _checkout;
    private readonly ILogger<RepeticaoPedido> _logger;

    public RepeticaoPedido(VeiculandoDataContext db, ITenantQueries tenant, AppCampanhasEscopo escopo,
        CheckoutPedidos checkout, ILogger<RepeticaoPedido> logger)
        => (_db, _tenant, _escopo, _checkout, _logger) = (db, tenant, escopo, checkout, logger);

    /// <summary>Períodos futuros em que o pedido pode ser repetido, com pontos livres e valor de cada um.</summary>
    public async Task<ResultadoCheckout> ConsultarAsync(ClaimsPrincipal user, int userId, string campanha, string pedido,
        CancellationToken ct)
    {
        var (erro, origem) = await OrigemAsync(user, userId, campanha, pedido, ct);
        if (erro != null) return erro;
        var opcoes = await OpcoesAsync(origem, null, ct);
        return ResultadoCheckout.Com(200, new
        {
            campanha,
            pedido,
            dataFimCampanha = origem.Campanha.DataFimPrevisto,
            pecas = origem.Pecas.Select(p => p.Value).OrderBy(c => c).ToArray(),
            maximoPeriodos = MaximoPeriodos,
            periodos = opcoes.Select(o => new
            {
                codigo = o.Periodo.Codigo,
                dataInicio = o.Periodo.DataInicio,
                dataFim = o.Periodo.DataFim,
                situacao = o.Motivo != null ? "bloqueado" : o.Indisponiveis.Length > 0 ? "parcial" : "disponivel",
                motivo = o.Motivo,
                pecasLivres = o.Livres.Length,
                pecasIndisponiveis = o.Indisponiveis,
                valor = o.Valor,
                substituiSimulacao = o.SubstituiSimulacao,
                ampliaCampanha = o.Motivo == null && o.Periodo.DataFim.Date > origem.Campanha.DataFimPrevisto.Date
            }).ToArray()
        });
    }

    /// <summary>Uma cotação assinada por período, só com os pontos livres dele.</summary>
    public async Task<ResultadoCheckout> CotarAsync(ClaimsPrincipal user, int userId, string campanha, string pedido,
        string[] periodos, CancellationToken ct)
    {
        var (erro, origem) = await OrigemAsync(user, userId, campanha, pedido, ct);
        if (erro != null) return erro;
        var fimAtual = origem.Campanha.DataFimPrevisto.Date;
        var opcoes = (await OpcoesAsync(origem, periodos, ct)).ToDictionary(o => o.Periodo.Codigo);

        var cotacoes = new List<object>();
        var falhas = new List<object>();
        var total = 0m;
        var fim = fimAtual;
        foreach (var codigo in periodos)
        {
            if (!opcoes.TryGetValue(codigo, out var opcao) || opcao.Motivo != null)
            {
                falhas.Add(new { periodo = codigo, motivo = opcao?.Motivo ?? "Período indisponível para repetição." });
                continue;
            }
            LimparContexto();
            var resultado = await _checkout.CotarAsync(user, userId, opcao.Livres, origem.Campanha.Id, codigo, ct,
                aposFimDaCampanha: true);
            var corpo = JsonSerializer.SerializeToElement(resultado.Corpo);
            if (resultado.Status != 200)
            {
                falhas.Add(new { periodo = codigo, motivo = Mensagem(corpo) });
                continue;
            }
            var valor = corpo.GetProperty("total").GetDecimal();
            cotacoes.Add(new
            {
                periodo = codigo,
                dataInicio = opcao.Periodo.DataInicio,
                dataFim = opcao.Periodo.DataFim,
                quoteId = corpo.GetProperty("quoteId").GetGuid(),
                total = valor,
                expiresAt = corpo.GetProperty("expiresAt").GetDateTime(),
                pecas = opcao.Livres.Length,
                pecasIndisponiveis = opcao.Indisponiveis
            });
            total += valor;
            if (opcao.Periodo.DataFim.Date > fim) fim = opcao.Periodo.DataFim.Date;
        }

        return ResultadoCheckout.Com(200, new
        {
            cotacoes,
            falhas,
            total,
            dataFimCampanha = fimAtual,
            novaDataFimCampanha = fim > fimAtual ? fim : (DateTime?)null
        });
    }

    /// <summary>
    /// Fecha as cotações, do período mais próximo para o mais distante. Cada uma usa a própria chave de
    /// idempotência, derivada da chave da confirmação: reenviar devolve os pedidos já criados e só
    /// tenta de novo os períodos que falharam.
    /// </summary>
    public async Task<ResultadoCheckout> ConfirmarAsync(ClaimsPrincipal user, int userId, string campanha, string pedido,
        Guid[] cotacoes, string versaoTermos, string chave, CancellationToken ct)
    {
        var (erro, origem) = await OrigemAsync(user, userId, campanha, pedido, ct);
        if (erro != null) return erro;
        var idCampanha = origem.Campanha.Id;
        var daCampanha = await _db.WlAppCheckoutQuotes.AsNoTracking()
            .Where(q => cotacoes.Contains(q.Id) && q.UsuarioId == userId && q.AfiliadaId == _tenant.AfiliadaId &&
                q.CampanhaId == idCampanha)
            .Join(_db.Periodos, q => q.CodigoPeriodo, p => p.Codigo, (q, p) => new { q.Id, p.Codigo, p.DataInicio })
            .ToListAsync(ct);
        if (daCampanha.Count != cotacoes.Length)
            return ResultadoCheckout.Com(404, new { message = "Cotação não encontrada." });

        var resultados = new List<object>();
        var confirmados = 0;
        var total = 0m;
        foreach (var cotacao in daCampanha.OrderBy(q => q.DataInicio))
        {
            LimparContexto();
            string motivo;
            try
            {
                var resultado = await _checkout.FecharAsync(user, userId, cotacao.Id, versaoTermos,
                    $"{chave}|{cotacao.Id:N}", ct, ampliarCampanha: true);
                if (resultado.Json != null)
                {
                    var recibo = JsonSerializer.Deserialize<JsonElement>(resultado.Json);
                    var valor = recibo.GetProperty("total").GetDecimal();
                    resultados.Add(new
                    {
                        periodo = cotacao.Codigo,
                        quoteId = cotacao.Id,
                        confirmado = true,
                        pedidos = recibo.GetProperty("orders").EnumerateArray()
                            .Select(o => o.GetProperty("code").GetString()).ToArray(),
                        total = valor,
                        motivo = (string)null
                    });
                    confirmados++;
                    total += valor;
                    continue;
                }
                motivo = resultado.Corpo == null ? MensagemFalha : Mensagem(JsonSerializer.SerializeToElement(resultado.Corpo));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Ex.: outra compra do mesmo ponto ao mesmo tempo. A transação deste período já foi desfeita.
                _logger.LogError(ex, "Falha ao repetir pedido no período {Periodo}, afiliada {AfiliadaId}.",
                    cotacao.Codigo, _tenant.AfiliadaId);
                motivo = MensagemFalha;
            }
            resultados.Add(new { periodo = cotacao.Codigo, quoteId = cotacao.Id, confirmado = false,
                pedidos = Array.Empty<string>(), total = 0m, motivo });
        }

        LimparContexto();
        var fim = await _db.Campanhas.AsNoTracking().Where(c => c.Id == idCampanha).Select(c => c.DataFimPrevisto).SingleAsync(ct);
        return ResultadoCheckout.Com(200, new { resultados, confirmados, total, dataFimCampanha = fim });
    }

    private sealed record Origem(Campanha Campanha, int IdCidade, int IdPeriodo, Dictionary<int, string> Pecas);

    private sealed record Opcao(Periodo Periodo, int[] Livres, string[] Indisponiveis, decimal Valor,
        bool SubstituiSimulacao, string Motivo);

    /// <summary>
    /// Ordem: fora do escopo → 404; campanha de outro responsável → 403; status que não aceita → 409;
    /// pedido inexistente, cancelado ou sem ponto desta exibidora → 404.
    /// </summary>
    private async Task<(ResultadoCheckout Erro, Origem Origem)> OrigemAsync(ClaimsPrincipal user, int userId,
        string codigoCampanha, string codigoPedido, CancellationToken ct)
    {
        static (ResultadoCheckout, Origem) Falha(int status, string mensagem) =>
            (ResultadoCheckout.Com(status, new { message = mensagem }), null);

        var escopo = await _escopo.ResolverAsync(user, userId, MensagemSemKyc, ct);
        if (escopo.StatusErro == 401) return (ResultadoCheckout.NaoAutorizado(), null);
        if (escopo.StatusErro.HasValue) return Falha(escopo.StatusErro.Value, escopo.MensagemErro);

        var daCampanha = escopo.MinhasCampanhas.Where(c => c.Codigo == codigoCampanha);
        var alvo = await daCampanha.Select(c => new { c.Id, c.Status }).FirstOrDefaultAsync(ct);
        if (alvo == null) return Falha(404, "Campanha não encontrada.");
        if (!await daCampanha.AnyAsync(escopo.CriadaPelaSessao, ct))
            return Falha(403, "Só quem fez o pedido pode repeti-lo.");
        if (StatusSemRepeticao.Contains(alvo.Status))
            return Falha(409, "Esta campanha não aceita novos pedidos.");

        var itens = await _db.PedidoItens.AsNoTracking()
            .Where(AppCampanhasEscopo.ItemDaExibidora(_tenant.AfiliadaId))
            .Where(i => i.Pedido.IdCampanha == alvo.Id && i.Pedido.Codigo == codigoPedido &&
                i.Pedido.Status != StatusPedidoEnum.Cancelado && i.Pedido.Status != StatusPedidoEnum.Revisado)
            .Select(i => new { i.IdPeca, i.Peca.Codigo, i.Pedido.IdCidade, i.Pedido.IdPeriodo })
            .ToListAsync(ct);
        if (itens.Count == 0) return Falha(404, "Pedido não encontrado.");

        var campanha = await _checkout.EligibleCampaign(escopo.Onboarding, escopo.Comprador, alvo.Id, escopo.Sessao)
            .SingleOrDefaultAsync(ct);
        if (campanha?.AnuncianteResponsavel?.Agencia == null)
            return Falha(409, "Campanha ou responsável comercial indisponível.");
        return (null, new Origem(campanha, itens[0].IdCidade, itens[0].IdPeriodo,
            itens.GroupBy(i => i.IdPeca).ToDictionary(g => g.Key, g => g.First().Codigo)));
    }

    private async Task<List<Opcao>> OpcoesAsync(Origem origem, string[] codigos, CancellationToken ct)
    {
        var ids = origem.Pecas.Keys.ToArray();
        var ativas = await _checkout.ActivePieces(ids).ToListAsync(ct);
        var tipos = ativas.Where(p => p.PeriodicidadePadrao != null).Select(p => p.PeriodicidadePadrao.Tipo).Distinct().ToList();
        var agora = DateTime.UtcNow;
        var inicioCampanha = origem.Campanha.DataInicioPrevisto;
        var consulta = _db.Periodos.Where(p => p.StatusExibicao == StatusExibicaoEnum.Ativo && p.DataInicio > agora &&
            p.DataFim >= inicioCampanha && p.Id != origem.IdPeriodo && tipos.Contains(p.Periodicidade.Tipo));
        if (codigos != null) consulta = consulta.Where(p => codigos.Contains(p.Codigo));
        var periodos = await consulta.OrderBy(p => p.DataInicio).ToListAsync(ct);
        var idsPeriodo = periodos.Select(p => p.Id).ToArray();

        var ocupadas = (await _tenant.PecaPeriodoStatus.AsNoTracking()
                .Where(s => ids.Contains(s.IdPeca) && idsPeriodo.Contains(s.IdPeriodo) && s.Status != StatusPecaPeriodoEnum.Disponivel)
                .Select(s => new { s.IdPeriodo, s.IdPeca }).ToListAsync(ct))
            .ToLookup(s => s.IdPeriodo, s => s.IdPeca);
        var existentes = (await _db.Pedidos.AsNoTracking()
                .Where(p => p.IdCampanha == origem.Campanha.Id && p.IdCidade == origem.IdCidade && idsPeriodo.Contains(p.IdPeriodo) &&
                    p.Status != StatusPedidoEnum.Cancelado && p.Status != StatusPedidoEnum.Revisado)
                .Select(p => new { p.IdPeriodo, p.Status }).ToListAsync(ct))
            .ToLookup(p => p.IdPeriodo, p => p.Status);

        return periodos.Select(periodo =>
        {
            var livres = ativas.Where(p => p.PeriodicidadePadrao?.Tipo == periodo.Periodicidade.Tipo &&
                !ocupadas[periodo.Id].Contains(p.Id)).ToList();
            var idsLivres = livres.Select(p => p.Id).ToArray();
            var indisponiveis = origem.Pecas.Where(p => !idsLivres.Contains(p.Key)).Select(p => p.Value).OrderBy(c => c).ToArray();
            var pedidos = existentes[periodo.Id].ToList();
            string motivo = null;
            var valor = 0m;
            if (pedidos.Any(s => s != StatusPedidoEnum.Simulacao)) motivo = "Já existe pedido nesta campanha, cidade e período.";
            else if (livres.Count == 0) motivo = "Nenhum ponto livre neste período.";
            else
            {
                var orcado = CheckoutPedidos.BuildOrders(origem.Campanha, periodo, livres, simulation: true);
                valor = orcado == null ? 0m : CheckoutPedidos.TotalDosItens(orcado);
                if (valor <= 0) motivo = "Pontos sem preço neste período.";
            }
            return new Opcao(periodo, idsLivres, indisponiveis, valor, motivo == null && pedidos.Count > 0, motivo);
        }).ToList();
    }

    /// <summary>
    /// Cada período começa com o contexto limpo: o que um período recusado deixou pendente não pode ir
    /// junto no SaveChanges do próximo.
    /// </summary>
    private void LimparContexto()
    {
        foreach (var entrada in _db.ChangeTracker.Entries().ToList()) entrada.State = EntityState.Detached;
    }

    private static string Mensagem(JsonElement corpo) =>
        corpo.ValueKind == JsonValueKind.Object && corpo.TryGetProperty("message", out var m) ? m.GetString() : MensagemFalha;
}
