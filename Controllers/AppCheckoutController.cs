using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Veiculando.Data.Contexts;
using Veiculando.Domain.Entities;
using Veiculando.Domain.Entities.Pedidos;
using Veiculando.Domain.Entities.WhiteLabel;
using Veiculando.Domain.Enums;
using Veiculando.Infra.Security;
using Veiculando.WhiteLabel.Api.Middleware;
using Veiculando.WhiteLabel.Api.Services;

namespace Veiculando.WhiteLabel.Api.Controllers;

/// <summary>
/// Cotação server-side do carrinho. O preço, a campanha e o período são
/// revalidados antes de qualquer gravação de Pedido.
/// </summary>
[ApiController]
[Route("api/wl/app/checkout")]
[Authorize]
public sealed class AppCheckoutController : ControllerBase
{
    private readonly VeiculandoDataContext _db;
    private readonly ITenantQueries _tenant;
    private readonly JwtSettings _jwt;
    private readonly CarteiraProspeccao _carteira;

    public AppCheckoutController(VeiculandoDataContext db, ITenantQueries tenant, IOptions<JwtSettings> jwt,
        CarteiraProspeccao carteira)
        => (_db, _tenant, _jwt, _carteira) = (db, tenant, jwt.Value, carteira);

    [HttpPost("quote")]
    [EnableRateLimiting(Startup.RateLimitEscrita)]
    public async Task<IActionResult> Quote([FromBody] QuoteRequest request, CancellationToken ct)
    {
        if (!TryUser(out var userId)) return Unauthorized();
        if (request?.PieceIds == null || request.PieceIds.Length == 0 || request.PieceIds.Length > 100 ||
            request.PieceIds.Any(id => id <= 0) || request.PieceIds.Distinct().Count() != request.PieceIds.Length ||
            request.CampaignId <= 0 || string.IsNullOrWhiteSpace(request.PeriodCode))
            return BadRequest(new { message = "Informe peças, campanha e período válidos." });

        var buyer = await _tenant.UsuariosAnunciante.SingleOrDefaultAsync(u => u.Id == userId, ct);
        if (buyer == null) return Unauthorized();
        var onboarding = await _db.WlAppOnboardings.AsNoTracking().SingleOrDefaultAsync(o =>
            o.UsuarioId == userId && o.AfiliadaId == _tenant.AfiliadaId, ct);
        if (onboarding?.Status != WlAppKycStatus.Aprovado || string.IsNullOrWhiteSpace(onboarding.Documento))
            return StatusCode(403, new { message = "O cadastro deve estar aprovado para cotar." });
        var sessao = await _carteira.ResolverAsync(User, buyer, ct);
        if (sessao.Modo == ModoSessaoApp.Recusada) return StatusCode(403, new { message = SessaoApp.MensagemRecusada });

        var campaign = await EligibleCampaign(onboarding, buyer, request.CampaignId, sessao).SingleOrDefaultAsync(ct);
        if (campaign == null) return NotFound(new { message = "Campanha não encontrada para este anunciante e exibidora." });
        if (campaign.AnuncianteResponsavel?.Agencia == null)
            return Conflict(new { message = "A campanha não possui responsável comercial habilitado para pedidos." });

        var period = await _db.Periodos.SingleOrDefaultAsync(p =>
            p.Codigo == request.PeriodCode && p.StatusExibicao == StatusExibicaoEnum.Ativo &&
            p.DataFim >= DateTime.UtcNow && p.DataInicio <= campaign.DataFimPrevisto &&
            p.DataFim >= campaign.DataInicioPrevisto, ct);
        if (period == null) return BadRequest(new { message = "Período indisponível para esta campanha." });

        var pieces = await ActivePieces(request.PieceIds).ToListAsync(ct);
        if (pieces.Count != request.PieceIds.Length)
            return BadRequest(new { message = "Uma ou mais peças não pertencem ao inventário publicado desta exibidora." });
        if (pieces.Any(p => p.PeriodicidadePadrao?.Tipo != period.Periodicidade.Tipo))
            return BadRequest(new { message = "As peças selecionadas não usam a periodicidade do período escolhido." });

        var unavailable = await _tenant.PecaPeriodoStatus.AsNoTracking().AnyAsync(s =>
            request.PieceIds.Contains(s.IdPeca) && s.IdPeriodo == period.Id &&
            s.Status != StatusPecaPeriodoEnum.Disponivel, ct);
        if (unavailable) return Conflict(new { message = "Uma ou mais peças já estão indisponíveis neste período." });

        var orders = BuildOrders(campaign, period, pieces, simulation: true);
        if (orders == null) return Conflict(new { message = "Não foi possível calcular a cotação com os dados comerciais atuais." });
        var items = pieces.OrderBy(p => p.Id).Select(p => new QuoteItem(p.Id, p.Codigo,
            Money(orders.SelectMany(o => o.Itens).Single(i => i.IdPeca == p.Id).ValorBruto))).ToArray();
        // VEI-SUP-42: o total é a soma dos itens já em centavos, que é o que o banco grava.
        // Truncar a soma dos valores brutos dava 1 centavo a mais que os pedidos.
        var total = TotalDosItens(orders);
        if (total <= 0) return Conflict(new { message = "A cotação não possui valor válido." });
        var json = JsonSerializer.Serialize(items);
        // SQL Server datetime arredonda frações de segundo; persistir um instante
        // exato evita que a assinatura mude após ler a cotação do banco.
        var nowTicks = DateTime.UtcNow.Ticks;
        var expiresAt = new DateTime(nowTicks - nowTicks % TimeSpan.TicksPerSecond, DateTimeKind.Utc).AddMinutes(15);
        var integrity = Sign(userId, _tenant.AfiliadaId, campaign.Id, period.Codigo, json, total, expiresAt);
        var quote = new WlAppCheckoutQuote(buyer, campaign.Id, period.Codigo, json, total, integrity, expiresAt);
        _db.WlAppCheckoutQuotes.Add(quote);
        await _db.SaveChangesAsync(ct);

        return Ok(new { quoteId = quote.Id, items = items.Select(i => new { id = i.Id, code = i.Code, serverPrice = i.ServerPrice }), total, expiresAt });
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

        var keyHash = HashKey(userId, _tenant.AfiliadaId, keyHeader[0]);
        using var transaction = _db.Database.BeginTransaction(IsolationLevel.Serializable);
        var previous = await _db.WlAppCheckoutSubmissions.AsNoTracking()
            .SingleOrDefaultAsync(s => s.IdempotencyHash == keyHash &&
                s.UsuarioId == userId && s.AfiliadaId == _tenant.AfiliadaId, ct);
        if (previous != null)
        {
            if (previous.QuoteId != request.QuoteId)
                return Conflict(new { message = "Esta chave já foi usada para outra cotação." });
            return Content(previous.CodigosPedidoJson, "application/json");
        }

        var quote = await _db.WlAppCheckoutQuotes.Include(q => q.Usuario)
            .SingleOrDefaultAsync(q => q.Id == request.QuoteId && q.UsuarioId == userId &&
                q.AfiliadaId == _tenant.AfiliadaId, ct);
        if (quote == null) return NotFound(new { message = "Cotação não encontrada." });
        if (quote.ConsumidaEm.HasValue || quote.ExpiraEm <= DateTime.UtcNow)
            return Conflict(new { message = "Cotação expirada ou já confirmada; solicite uma nova." });

        QuoteItem[] quotedItems;
        try { quotedItems = JsonSerializer.Deserialize<QuoteItem[]>(quote.PecasJson); }
        catch (JsonException) { return Conflict(new { message = "Cotação inválida; solicite uma nova." }); }
        if (quotedItems == null || quotedItems.Length == 0 || quotedItems.Length > 100 ||
            quotedItems.Any(i => i.Id <= 0) || quotedItems.Select(i => i.Id).Distinct().Count() != quotedItems.Length)
            return Conflict(new { message = "Cotação inválida; solicite uma nova.", code = "invalid_snapshot" });
        if (!FixedEquals(quote.Integridade, Sign(userId, _tenant.AfiliadaId, quote.CampanhaId,
                quote.CodigoPeriodo, quote.PecasJson, quote.ValorTotal, quote.ExpiraEm)))
            return Conflict(new { message = "Cotação inválida; solicite uma nova.", code = "invalid_integrity" });

        var onboarding = await _db.WlAppOnboardings.AsNoTracking().SingleOrDefaultAsync(o =>
            o.UsuarioId == userId && o.AfiliadaId == _tenant.AfiliadaId, ct);
        if (onboarding?.Status != WlAppKycStatus.Aprovado || string.IsNullOrWhiteSpace(onboarding.Documento))
            return StatusCode(403, new { message = "O cadastro deve estar aprovado para fechar o pedido." });
        var buyer = await _tenant.UsuariosAnunciante.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId, ct);
        if (buyer == null) return Unauthorized();
        var sessao = await _carteira.ResolverAsync(User, buyer, ct);
        if (sessao.Modo == ModoSessaoApp.Recusada) return StatusCode(403, new { message = SessaoApp.MensagemRecusada });
        var campaign = await EligibleCampaign(onboarding, buyer, quote.CampanhaId, sessao).SingleOrDefaultAsync(ct);
        if (campaign?.AnuncianteResponsavel?.Agencia == null)
            return Conflict(new { message = "Campanha ou responsável comercial indisponível." });
        var period = await _db.Periodos.SingleOrDefaultAsync(p =>
            p.Codigo == quote.CodigoPeriodo && p.StatusExibicao == StatusExibicaoEnum.Ativo &&
            p.DataFim >= DateTime.UtcNow && p.DataInicio <= campaign.DataFimPrevisto &&
            p.DataFim >= campaign.DataInicioPrevisto, ct);
        if (period == null) return Conflict(new { message = "Período indisponível; solicite nova cotação." });
        var ids = quotedItems.Select(i => i.Id).ToArray();
        var pieces = await ActivePieces(ids).ToListAsync(ct);
        if (pieces.Count != ids.Length || pieces.Any(p => p.PeriodicidadePadrao?.Tipo != period.Periodicidade.Tipo))
            return Conflict(new { message = "Inventário alterado; solicite nova cotação." });
        var status = await _tenant.PecaPeriodoStatus.Where(s => ids.Contains(s.IdPeca) && s.IdPeriodo == period.Id)
            .ToListAsync(ct);
        if (status.Any(s => s.Status != StatusPecaPeriodoEnum.Disponivel))
            return Conflict(new { message = "Uma ou mais peças ficaram indisponíveis; solicite nova cotação." });

        var orders = BuildOrders(campaign, period, pieces, simulation: false);
        if (orders == null || TotalDosItens(orders) != quote.ValorTotal ||
            quotedItems.Any(i => !pieces.Any(p => p.Id == i.Id && p.Codigo == i.Code) ||
                Money(orders.SelectMany(o => o.Itens).Single(item => item.IdPeca == i.Id).ValorBruto) != i.ServerPrice))
            return Conflict(new { message = "Preço ou disponibilidade alterados; solicite nova cotação." });

        var cityIds = pieces.Select(p => p.Local.IdCidade).Distinct().ToArray();
        if (!await SubstituirSimulacoesAsync(campaign.Id, period.Id, cityIds, ct))
            return Conflict(new { message = "Já existe pedido nesta campanha, cidade e período." });

        // Na prospecção quem cria o pedido é o usuário da exibidora que emitiu a
        // sessão, não o anunciante da campanha. O emissor vem do resgate gravado
        // no banco, nunca de valor do cliente.
        var resgate = await ResgateDaSessaoDeProspeccaoAsync(ct);
        foreach (var order in orders)
        {
            if (resgate != null)
                order.RegistrarOrigem(FonteOrigemEnum.WhiteLabel, resgate.AfiliadaId, resgate.OperadorId);
            else
                order.RegistrarOrigem(FonteOrigemEnum.WhiteLabel, campaign.IdAgencia, campaign.IdUsuarioAnunciante);
            campaign.AdicionarPedido(order);
            _db.Pedidos.Add(order);
            foreach (var item in order.Itens)
            {
                var existing = status.SingleOrDefault(s => s.IdPeca == item.IdPeca);
                if (existing == null)
                    _db.PecaPeriodoStatus.Add(new PecaPeriodoStatus(item.Peca, period, order));
            }
        }
        foreach (var reserve in PedidoReserva.GerarPedidosDeReserva(orders))
            _db.PedidosReserva.Add(reserve);

        quote.Consumir(DateTime.UtcNow);
        var receipt = JsonSerializer.Serialize(new
        {
            quoteId = quote.Id,
            orders = orders.Select(o => new { code = o.Codigo, city = o.Cidade.Nome, period = period.Codigo }).ToArray(),
            total = quote.ValorTotal,
            termsVersion = request.TermsVersion,
            acceptedAt = DateTime.UtcNow
        });
        _db.WlAppCheckoutSubmissions.Add(new WlAppCheckoutSubmission(quote, keyHash, receipt));
        if (resgate != null)
            _db.WlProspeccaoSessaoEventos.Add(WlProspeccaoSessaoEvento.PedidoCriado(
                resgate, JsonSerializer.Serialize(orders.Select(o => o.Codigo).ToArray())));
        await _db.SaveChangesAsync(ct);
        foreach (var available in status)
        {
            var updated = await _db.Database.ExecuteSqlCommandAsync(
                "UPDATE dbo.PecaPeriodoStatus SET Status = 1, IdPedido = @p0 WHERE Id = @p1 AND Status = 0",
                orders.Single(o => o.Itens.Any(i => i.IdPeca == available.IdPeca)).Id, available.Id);
            if (updated != 1)
                return Conflict(new { message = "Grade de disponibilidade alterada; solicite nova cotação." });
        }
        transaction.Commit();
        return Content(receipt, "application/json");
    }

    /// <summary>
    /// Salva o carrinho como simulação (VEI-SUP-62): pedidos com status
    /// <c>Simulacao</c>, como o PedidoCadastroHandler do Core faz. Simulação não
    /// checa nem bloqueia a grade (sem PecaPeriodoStatus) e não gera pedido de
    /// reserva; só respeita um pedido por campanha, cidade e período.
    /// </summary>
    [HttpPost("simulations")]
    [EnableRateLimiting(Startup.RateLimitEscrita)]
    public async Task<IActionResult> Simulations([FromBody] QuoteRequest request, CancellationToken ct)
    {
        if (!TryUser(out var userId)) return Unauthorized();
        if (request?.PieceIds == null || request.PieceIds.Length == 0 || request.PieceIds.Length > 100 ||
            request.PieceIds.Any(id => id <= 0) || request.PieceIds.Distinct().Count() != request.PieceIds.Length ||
            request.CampaignId <= 0 || string.IsNullOrWhiteSpace(request.PeriodCode))
            return BadRequest(new { message = "Informe peças, campanha e período válidos." });

        var buyer = await _tenant.UsuariosAnunciante.SingleOrDefaultAsync(u => u.Id == userId, ct);
        if (buyer == null) return Unauthorized();
        var onboarding = await _db.WlAppOnboardings.AsNoTracking().SingleOrDefaultAsync(o =>
            o.UsuarioId == userId && o.AfiliadaId == _tenant.AfiliadaId, ct);
        if (onboarding?.Status != WlAppKycStatus.Aprovado || string.IsNullOrWhiteSpace(onboarding.Documento))
            return StatusCode(403, new { message = "O cadastro deve estar aprovado para salvar simulação." });
        var sessao = await _carteira.ResolverAsync(User, buyer, ct);
        if (sessao.Modo == ModoSessaoApp.Recusada) return StatusCode(403, new { message = SessaoApp.MensagemRecusada });

        var campaign = await EligibleCampaign(onboarding, buyer, request.CampaignId, sessao).SingleOrDefaultAsync(ct);
        if (campaign == null) return NotFound(new { message = "Campanha não encontrada para este anunciante e exibidora." });
        if (campaign.AnuncianteResponsavel?.Agencia == null)
            return Conflict(new { message = "A campanha não possui responsável comercial habilitado para pedidos." });

        var period = await _db.Periodos.SingleOrDefaultAsync(p =>
            p.Codigo == request.PeriodCode && p.StatusExibicao == StatusExibicaoEnum.Ativo &&
            p.DataFim >= DateTime.UtcNow && p.DataInicio <= campaign.DataFimPrevisto &&
            p.DataFim >= campaign.DataInicioPrevisto, ct);
        if (period == null) return BadRequest(new { message = "Período indisponível para esta campanha." });

        var pieces = await ActivePieces(request.PieceIds).ToListAsync(ct);
        if (pieces.Count != request.PieceIds.Length)
            return BadRequest(new { message = "Uma ou mais peças não pertencem ao inventário publicado desta exibidora." });
        if (pieces.Any(p => p.PeriodicidadePadrao?.Tipo != period.Periodicidade.Tipo))
            return BadRequest(new { message = "As peças selecionadas não usam a periodicidade do período escolhido." });

        var orders = BuildOrders(campaign, period, pieces, simulation: true);
        if (orders == null) return Conflict(new { message = "Não foi possível montar a simulação com os dados comerciais atuais." });

        using var transaction = _db.Database.BeginTransaction(IsolationLevel.Serializable);
        var cityIds = pieces.Select(p => p.Local.IdCidade).Distinct().ToArray();
        if (!await SubstituirSimulacoesAsync(campaign.Id, period.Id, cityIds, ct))
            return Conflict(new { message = "Já existe pedido nesta campanha, cidade e período." });

        // O contexto não faz lazy loading: Campanha.AdicionarPedido recalcularia o status só
        // com a simulação nova e rebaixaria para Simulacao uma campanha com pedido de verdade.
        // Simulação não é venda, então só mexe no status de campanha que ainda não tem pedido.
        var temPedidoReal = await _db.Pedidos.AnyAsync(p => p.IdCampanha == campaign.Id &&
            p.Status != StatusPedidoEnum.Cancelado && p.Status != StatusPedidoEnum.Revisado &&
            p.Status != StatusPedidoEnum.Simulacao, ct);
        var resgate = await ResgateDaSessaoDeProspeccaoAsync(ct);
        foreach (var order in orders)
        {
            if (resgate != null)
                order.RegistrarOrigem(FonteOrigemEnum.WhiteLabel, resgate.AfiliadaId, resgate.OperadorId);
            else
                order.RegistrarOrigem(FonteOrigemEnum.WhiteLabel, campaign.IdAgencia, campaign.IdUsuarioAnunciante);
            if (!temPedidoReal) campaign.AdicionarPedido(order);
            _db.Pedidos.Add(order);
        }
        // Simulação não é venda: não entra na trilha de pedidos da Prospecção.
        // A origem (vendedora) fica no próprio pedido e vale se ele for fechado.
        await _db.SaveChangesAsync(ct);
        transaction.Commit();

        return Ok(new
        {
            campaignId = campaign.Id,
            orders = orders.Select(o => new { code = o.Codigo, city = o.Cidade.Nome, period = period.Codigo }).ToArray(),
            total = TotalDosItens(orders)
        });
    }

    /// <summary>
    /// Um pedido por campanha, cidade e período. Se o que existe ali é só simulação,
    /// ela é cancelada (como o "excluir simulação" do Core, que só muda o status) e o
    /// novo pedido ou simulação toma o lugar; pedido de verdade continua bloqueando.
    /// Sem isso, quem salvava a simulação não conseguia mais fechar o pedido pelo App,
    /// que não tem aprovar/excluir simulação (VEI-SUP-62). Roda dentro da transação do chamador.
    /// </summary>
    private async Task<bool> SubstituirSimulacoesAsync(int campaignId, int periodId, int[] cityIds, CancellationToken ct)
    {
        var existentes = await _db.Pedidos.AsNoTracking()
            .Where(p => p.IdCampanha == campaignId && p.IdPeriodo == periodId && cityIds.Contains(p.IdCidade) &&
                p.Status != StatusPedidoEnum.Cancelado && p.Status != StatusPedidoEnum.Revisado)
            .Select(p => new { p.Id, p.Status }).ToListAsync(ct);
        if (existentes.Any(p => p.Status != StatusPedidoEnum.Simulacao)) return false;
        foreach (var simulacao in existentes)
            await _db.Database.ExecuteSqlCommandAsync(
                "UPDATE dbo.Pedido SET Status = @p0, DataAtualizacao = GETUTCDATE() WHERE Id = @p1 AND Status = @p2",
                ct, (int)StatusPedidoEnum.Cancelado, simulacao.Id, (int)StatusPedidoEnum.Simulacao);
        return true;
    }

    internal IQueryable<Campanha> EligibleCampaign(WlAppOnboarding onboarding, WlUsuarioAnunciante buyer, int campaignId,
        SessaoApp sessao)
    {
        var query = _db.Campanhas
        .Include(c => c.Cliente).Include(c => c.Agencia.ContratosCliente)
        .Include(c => c.AnuncianteResponsavel.Agencia)
        .Where(c => c.Id == campaignId && c.StatusExibicao == StatusExibicaoEnum.Ativo &&
            c.Status != StatusCampanhaEnum.Cancelada && c.Status != StatusCampanhaEnum.Aprovada &&
            c.Cliente.AfiliadasVinculadas.Any(v => v.IdAfiliada == _tenant.AfiliadaId &&
                v.Status == StatusVinculoEnum.Ativo));
        // VEI-RD-157: a sessão de carteira vem antes do "ad", que é o tipo da casa.
        if (sessao.Modo == ModoSessaoApp.Carteira)
        {
            if (!buyer.AgenciaId.HasValue) return query.Where(c => false);
            var liberados = _carteira.ClientesLiberados(sessao.VendedorId, buyer.AgenciaId.Value);
            return query.Where(c => c.IdAgencia == buyer.AgenciaId.Value && liberados.Contains(c.IdCliente) &&
                c.AnuncianteResponsavel.Email.Endereco == buyer.Email.Endereco &&
                c.Agencia.AfiliadasVinculadas.Any(v => v.IdAfiliada == _tenant.AfiliadaId &&
                    v.Status == StatusVinculoEnum.Ativo));
        }
        if (sessao.Modo != ModoSessaoApp.Comum) return query.Where(c => false);
        if (onboarding.TipoConta == "ad" && buyer.ClienteId.HasValue && buyer.AgenciaId.HasValue)
            return query.Where(c => c.IdCliente == buyer.ClienteId.Value && c.IdAgencia == buyer.AgenciaId.Value &&
                c.AnuncianteResponsavel.Email.Endereco == buyer.Email.Endereco &&
                c.Agencia.AfiliadasVinculadas.Any(v => v.IdAfiliada == _tenant.AfiliadaId &&
                    v.Status == StatusVinculoEnum.Ativo) &&
                c.Agencia.ContratosCliente.Any(link => link.IdCliente == c.IdCliente &&
                    link.StatusExibicao == StatusExibicaoEnum.Ativo &&
                    link.DataInicioContrato <= DateTime.UtcNow && link.DataExpiracaoContrato >= DateTime.UtcNow));
        if (onboarding.TipoConta == "ag" && buyer.AgenciaId.HasValue)
            return query.Where(c => c.IdAgencia == buyer.AgenciaId.Value &&
                c.AnuncianteResponsavel.Email.Endereco == buyer.Email.Endereco &&
                c.Agencia.AfiliadasVinculadas.Any(v => v.IdAfiliada == _tenant.AfiliadaId &&
                    v.Status == StatusVinculoEnum.Ativo) &&
                c.Agencia.ContratosCliente.Any(link => link.IdCliente == c.IdCliente &&
                    link.StatusExibicao == StatusExibicaoEnum.Ativo &&
                    link.DataInicioContrato <= DateTime.UtcNow && link.DataExpiracaoContrato >= DateTime.UtcNow));
        if (onboarding.TipoConta == "pj")
        {
            // CNPJ gravado com ou sem máscara: compara só os dígitos (VEI-SUP-68).
            var documento = CarteiraProspeccao.Digitos(onboarding.Documento);
            return query.Where(c => c.Cliente.Cnpj.Numero.Replace(".", "").Replace("/", "").Replace("-", "").Replace(" ", "") == documento);
        }
        return query.Where(c => false);
    }

    internal IQueryable<Peca> ActivePieces(int[] ids) => _tenant.Pecas
        .Include(p => p.Local.Cidade)
        .Include(p => p.Local.Afiliada)
        .Include(p => p.ValoresSazonais.Select(v => v.Periodo))
        .Where(p => ids.Contains(p.Id) && p.StatusExibicao == StatusExibicaoEnum.Ativo &&
            p.Local.StatusExibicao == StatusExibicaoEnum.Ativo);

    internal static List<Pedido> BuildOrders(Campanha campaign, Periodo period, List<Peca> pieces, bool simulation)
    {
        var orders = new List<Pedido>();
        foreach (var group in pieces.GroupBy(p => p.Local.IdCidade))
        {
            var city = group.First().Local.Cidade;
            var order = new Pedido(campaign, campaign.AnuncianteResponsavel, city, period,
                null, null, null, null, null, simulation);
            foreach (var piece in group) order.AddItem(piece);
            if (!order.IsValid() || order.Itens.Count != group.Count()) return null;
            orders.Add(order);
        }
        return orders;
    }

    internal string Sign(int userId, int tenantId, int campaignId, string periodCode,
        string piecesJson, decimal total, DateTime expiresAt)
    {
        var value = string.Join("|", userId, tenantId, campaignId, periodCode, piecesJson,
            total.ToString("0.00", CultureInfo.InvariantCulture), expiresAt.Ticks);
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(_jwt.Secret));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }

    private static string HashKey(int userId, int tenantId, string key)
    {
        var input = Encoding.UTF8.GetBytes($"{tenantId}|{userId}|{key}");
        return Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
    }

    // Os valores do Pedido no Core são gravados em decimal(18,2) pelo EF6.
    // Alinhar a cotação à mesma escala evita assinar um total que muda ao persistir.
    private static decimal Money(decimal value) => decimal.Truncate(value * 100m) / 100m;

    /// <summary>Soma dos itens em centavos (truncados, como o decimal(18,2) do PedidoItem grava).</summary>
    internal static decimal TotalDosItens(IEnumerable<Pedido> orders) =>
        orders.SelectMany(o => o.Itens).Sum(i => Money(i.ValorBruto));

    private static bool FixedEquals(string actual, string expected)
    {
        if (actual == null || actual.Length != expected.Length) return false;
        try { return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(actual), Convert.FromHexString(expected)); }
        catch (FormatException) { return false; }
    }

    /// <summary>
    /// Resgate da sessão de prospecção em que o checkout acontece, ou nulo fora dela.
    /// </summary>
    /// <remarks>
    /// Dá a origem do pedido (afiliada + usuário da exibidora que emitiu a sessão) e
    /// liga o evento <c>PedidoCriado</c> à trilha (VEI-RD-83, cenário 7), no mesmo
    /// SaveChanges dos pedidos: pedido sem trilha ou trilha sem pedido não existem.
    /// A sessão é achada pelo <c>jti</c> do JWT do App, que é o <c>WlAppSessao.Id</c>
    /// gravado no resgate.
    /// </remarks>
    private async Task<WlProspeccaoSessaoEvento> ResgateDaSessaoDeProspeccaoAsync(CancellationToken ct)
    {
        if (User.FindFirstValue("Prospeccao") != "true" ||
            !Guid.TryParseExact(User.FindFirstValue("jti"), "N", out var sessaoId))
            return null;

        return await _tenant.ProspeccaoEventos.AsNoTracking().SingleOrDefaultAsync(e =>
            e.AppSessaoId == sessaoId && e.Evento == WlProspeccaoEventoTipo.Resgatada, ct);
    }

    internal bool TryUser(out int id)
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

    public sealed record QuoteItem(int Id, string Code, decimal ServerPrice);
}
