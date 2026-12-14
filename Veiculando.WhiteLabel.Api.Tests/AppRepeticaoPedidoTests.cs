using System;
using System.Collections.Generic;
using System.Data.Entity;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Veiculando.Data.Contexts;
using Veiculando.Domain.Enums;
using Veiculando.WhiteLabel.Api.Tests.Infrastructure;
using Xunit;
using static Veiculando.WhiteLabel.Api.Tests.AppMinhasCampanhasEscopoTests;

namespace Veiculando.WhiteLabel.Api.Tests;

/// <summary>
/// VEI-RD-192: repetir um pedido da campanha em outros períodos, com os mesmos pontos. Pedido do
/// cliente Aurum: contrato anual de 26 bi-semanas sem montar o carrinho 26 vezes.
/// </summary>
[Collection(DatabaseCollection.Nome)]
public sealed class AppRepeticaoPedidoTests
{
    private readonly SqlServerFixture _db;
    public AppRepeticaoPedidoTests(SqlServerFixture db) => _db = db;

    [Fact]
    public async Task Consulta_mostra_livres_parciais_bloqueados_e_preco_de_cada_periodo()
    {
        using var c = await CenarioAsync(9486, 6);
        await OcuparAsync(c, 1, c.Peca1);
        await OcuparAsync(c, 2, c.Peca1);
        await OcuparAsync(c, 2, c.Peca2);
        await PedidoNoPeriodoAsync(c, 3, StatusPedidoEnum.Solicitado);
        await PedidoNoPeriodoAsync(c, 4, StatusPedidoEnum.Simulacao);
        await PrecoAsync(c.Peca1, c.Periodos[5], 12_345.67m);

        var json = await JsonAsync(c.App, c.Rota);
        var periodos = json.GetProperty("periodos").EnumerateArray()
            .Where(p => c.Codigos.Contains(p.GetProperty("codigo").GetString())).ToList();
        periodos.Select(p => p.GetProperty("situacao").GetString())
            .Should().Equal("disponivel", "parcial", "bloqueado", "bloqueado", "disponivel", "disponivel");

        periodos[0].GetProperty("ampliaCampanha").GetBoolean().Should().BeFalse("termina dentro da campanha");
        periodos[1].GetProperty("ampliaCampanha").GetBoolean().Should().BeTrue();
        periodos[1].GetProperty("pecasIndisponiveis").EnumerateArray().Select(p => p.GetString()).Should().Equal("P-RP-9486-1");
        periodos[2].GetProperty("motivo").GetString().Should().Contain("Nenhum ponto livre");
        periodos[3].GetProperty("motivo").GetString().Should().Contain("Já existe pedido");
        periodos[4].GetProperty("substituiSimulacao").GetBoolean().Should().BeTrue();
        var normal = periodos[0].GetProperty("valor").GetDecimal();
        periodos[5].GetProperty("valor").GetDecimal().Should().NotBe(normal, "o preço é o da tabela do período");

        // A cotação de cada período bate com o valor mostrado; o parcial leva só o ponto livre.
        var cotacao = await CotarAsync(c, c.Codigos);
        cotacao.GetProperty("falhas").EnumerateArray().Select(f => f.GetProperty("periodo").GetString())
            .Should().Equal(c.Codigos[2], c.Codigos[3]);
        foreach (var q in cotacao.GetProperty("cotacoes").EnumerateArray())
            q.GetProperty("total").GetDecimal().Should().Be(periodos.Single(p =>
                p.GetProperty("codigo").GetString() == q.GetProperty("periodo").GetString()).GetProperty("valor").GetDecimal());

        // O checkout comum continua recusando período fora das datas da campanha.
        var comum = await c.App.PostAsJsonAsync("/api/wl/app/checkout/quote",
            new { pieceIds = new[] { c.Peca2 }, campaignId = c.Campanha, periodCode = c.Codigos[5] });
        comum.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var confirmado = await ConfirmarAsync(c, Ids(cotacao), "chave-9486");
        confirmado.GetProperty("confirmados").GetInt32().Should().Be(4, confirmado.ToString());
        using var ctx = new VeiculandoDataContext();
        var parcial = c.Periodos[1];
        (await ctx.PedidoItens.Where(i => i.Pedido.IdCampanha == c.Campanha && i.IdPeriodo == parcial).Select(i => i.IdPeca).ToListAsync())
            .Should().Equal(c.Peca2);
        var simulado = c.Periodos[4];
        (await ctx.Pedidos.Where(p => p.IdCampanha == c.Campanha && p.IdPeriodo == simulado).Select(p => p.Status).ToListAsync())
            .Should().BeEquivalentTo(new[] { StatusPedidoEnum.Cancelado, StatusPedidoEnum.Solicitado });
    }

    [Fact]
    public async Task Repete_em_26_periodos_uma_falha_nao_desfaz_os_outros_e_o_reenvio_nao_duplica()
    {
        using var c = await CenarioAsync(9487, 26);
        var cotacao = await CotarAsync(c, c.Codigos);
        cotacao.GetProperty("falhas").GetArrayLength().Should().Be(0);
        cotacao.GetProperty("novaDataFimCampanha").GetDateTime().Should().Be(c.Fim(25));
        var ids = Ids(cotacao);
        ids.Should().HaveCount(26);

        // Entre a cotação e a confirmação, alguém compra um ponto no meio e outro no último período.
        await OcuparAsync(c, 10, c.Peca1);
        await OcuparAsync(c, 25, c.Peca1);

        var primeira = await ConfirmarAsync(c, ids, "chave-9487");
        primeira.GetProperty("confirmados").GetInt32().Should().Be(24, primeira.ToString());
        var falhas = primeira.GetProperty("resultados").EnumerateArray().Where(r => !r.GetProperty("confirmado").GetBoolean()).ToList();
        falhas.Select(f => f.GetProperty("periodo").GetString()).Should().Equal(c.Codigos[10], c.Codigos[25]);
        falhas.Should().OnlyContain(f => f.GetProperty("motivo").GetString().Contains("indisponíveis"));
        primeira.GetProperty("dataFimCampanha").GetDateTime().Should().Be(c.Fim(24), "o período que falhou não amplia a campanha");

        var segunda = await ConfirmarAsync(c, ids, "chave-9487");
        Pedidos(segunda).Should().Equal(Pedidos(primeira), "reenviar devolve os mesmos pedidos");
        // Outra chave com as mesmas cotações também não cria nada.
        (await ConfirmarAsync(c, ids, "outra-chave-9487")).GetProperty("confirmados").GetInt32().Should().Be(0);

        using var ctx = new VeiculandoDataContext();
        var pedidos = await ctx.Pedidos.Where(p => p.IdCampanha == c.Campanha).ToListAsync();
        pedidos.Should().HaveCount(25, "o original e os 24 repetidos");
        pedidos.Where(p => p.Id != c.Pedido).Should().OnlyContain(p => p.Status == StatusPedidoEnum.Solicitado);
        pedidos.Single(p => p.Id == c.Pedido).Status.Should().Be(StatusPedidoEnum.Confirmado, "o original não muda");
        (await ctx.PedidoItens.CountAsync(i => i.IdPedido == c.Pedido)).Should().Be(2);
        (await ctx.PedidosReserva.CountAsync(r => r.Pedido.IdCampanha == c.Campanha)).Should().Be(24, "cada pedido vai para a exibidora confirmar");
        var campanha = await ctx.Campanhas.SingleAsync(x => x.Id == c.Campanha);
        campanha.DataFimPrevisto.Should().Be(c.Fim(24));
        campanha.DataInicioPrevisto.Should().Be(DateTime.UtcNow.Date);
        campanha.Nome.Should().Be("RP9487C");
        campanha.Verba.Should().Be(50_000m, "só a data final muda");
    }

    [Fact]
    public async Task Recusa_campanha_em_exibicao_pedido_inexistente_outra_sessao_e_entrada_invalida()
    {
        using var c = await CenarioAsync(9488, 1);
        var cotacao = Ids(await CotarAsync(c, c.Codigos));
        (await JsonAsync(c.App, "/api/wl/app/campaigns/RP9488C")).GetProperty("podeRepetirPedido").GetBoolean().Should().BeTrue();

        (await c.App.GetAsync("/api/wl/app/campaigns/RP9488C/pedidos/NAO-EXISTE/repeticao")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await c.App.PostAsJsonAsync($"{c.Rota}/cotacao", new { periodos = Array.Empty<string>() })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await c.App.PostAsJsonAsync($"{c.Rota}/cotacao", new { periodos = Enumerable.Range(0, 27).Select(i => $"X{i}") }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await EnviarAsync(c.App, c.Rota, cotacao, null)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "sem chave de idempotência");
        (await EnviarAsync(c.App, c.Rota, new[] { Guid.NewGuid() }, "k1")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // O pj dono do CNPJ vê a campanha da agência, mas não compra por ela.
        const string emailPj = "rd192-pj-9488@exemplo.com";
        var cnpjPj = ProspeccaoCarteiraTests.Cnpj(9488, 1);
        await Seed.AnuncianteAsync(9488, emailPj, cnpjPj);
        await AprovarAsync(9488, emailPj, "pj", cnpjPj);
        using var pj = await LoginAsync(c.Factory, emailPj);
        (await pj.GetAsync(c.Rota)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await EnviarAsync(pj, c.Rota, cotacao, "k2")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Outra agência da mesma exibidora nem sabe que a campanha existe.
        const string emailOutra = "rd192-ag2-9488@exemplo.com";
        var cnpjOutra = ProspeccaoCarteiraTests.Cnpj(9488, 8);
        var (outraAgencia, _) = await AgenciaAsync(9488, cnpjOutra, emailOutra);
        await Seed.AnuncianteAsync(9488, emailOutra, cnpjOutra);
        await AprovarAsync(9488, emailOutra, "ag", cnpjOutra, outraAgencia);
        using var outra = await LoginAsync(c.Factory, emailOutra);
        (await outra.GetAsync(c.Rota)).StatusCode.Should().Be(HttpStatusCode.NotFound);

        using (var ctx = new VeiculandoDataContext())
            await ctx.Database.ExecuteSqlCommandAsync("UPDATE dbo.Campanha SET Status = @p0 WHERE Id = @p1", (int)StatusCampanhaEnum.Checking, c.Campanha);
        (await c.App.GetAsync(c.Rota)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await EnviarAsync(c.App, c.Rota, cotacao, "k3")).StatusCode.Should().Be(HttpStatusCode.Conflict, "viraria rascunho em plena exibição");
        (await JsonAsync(c.App, "/api/wl/app/campaigns/RP9488C")).GetProperty("podeRepetirPedido").GetBoolean().Should().BeFalse();
        using var fim = new VeiculandoDataContext();
        (await fim.Pedidos.CountAsync(p => p.IdCampanha == c.Campanha)).Should().Be(1);
    }

    // ---- apoio ----

    private sealed record Cenario(WlApiFactory Factory, HttpClient App, int Campanha, int Responsavel, int Pedido, int Peca1, int Peca2,
        int[] Periodos, string[] Codigos, string Rota) : IDisposable
    {
        /// <summary>Períodos de 14 dias em sequência; o primeiro cabe na campanha, que vai até hoje + 30.</summary>
        public static DateTime InicioDe(int i) => DateTime.UtcNow.Date.AddDays(16 + 14 * i);
        public DateTime Fim(int i) => InicioDe(i).AddDays(13);
        public void Dispose() { App.Dispose(); Factory.Dispose(); }
    }

    private async Task<Cenario> CenarioAsync(int tenant, int quantidade)
    {
        var email = $"rd192-ag-{tenant}@exemplo.com";
        var p1 = await Seed.PecaAsync(await Seed.LocalAsync(tenant, $"RP{tenant}"), $"P-RP-{tenant}-1");
        var p2 = await Seed.PecaAsync(await Seed.LocalAsync(tenant, $"RQ{tenant}"), $"P-RP-{tenant}-2");
        await Seed.ReservaAsync(tenant, $"RP-{tenant}", p1);
        var cnpj = ProspeccaoCarteiraTests.Cnpj(tenant, 9);
        var (agencia, responsavel) = await AgenciaAsync(tenant, cnpj, email);
        var cliente = await ClienteAsync(tenant, $"RP{tenant}", "Cliente Anual", ProspeccaoCarteiraTests.Cnpj(tenant, 1));
        await ContratoAsync(agencia, cliente, DateTime.UtcNow.AddYears(2));
        var campanha = await CampanhaAsync($"RP{tenant}C", agencia, responsavel, cliente, StatusCampanhaEnum.PedidoEmAberto, 50_000m);
        var pedido = await PedidoAsync(campanha, $"RP{tenant}C-0001", StatusPedidoEnum.Confirmado);
        await ItemAsync(pedido, p1, StatusPedidoItemEnum.Reservado, 1m);
        await ItemAsync(pedido, p2, StatusPedidoItemEnum.Reservado, 1m);

        var codigos = Enumerable.Range(0, quantidade).Select(i => $"R{tenant}-{i:D2}").ToArray();
        var ids = new List<int>();
        using (var ctx = new VeiculandoDataContext())
            for (var i = 0; i < quantidade; i++)
                ids.Add(await ctx.Database.SqlQuery<int>(@"
INSERT dbo.Periodo (Codigo, Periodicidade, DataInicio, DataFim, StatusExibicao)
VALUES (@p0, (SELECT Periodicidade FROM dbo.Peca WHERE Id = @p3), @p1, @p2, 1);
SELECT CAST(SCOPE_IDENTITY() AS int);", codigos[i], Cenario.InicioDe(i), Cenario.InicioDe(i).AddDays(13), p1).SingleAsync());

        await Seed.AnuncianteAsync(tenant, email, cnpj);
        await AprovarAsync(tenant, email, "ag", cnpj, agencia);
        var factory = new WlApiFactory(_db, tenant);
        var app = await LoginAsync(factory, email);
        return new Cenario(factory, app, campanha, responsavel, pedido, p1, p2, ids.ToArray(), codigos,
            $"/api/wl/app/campaigns/RP{tenant}C/pedidos/RP{tenant}C-0001/repeticao");
    }

    private static async Task OcuparAsync(Cenario c, int periodo, int peca)
    {
        using var ctx = new VeiculandoDataContext();
        await ctx.Database.ExecuteSqlCommandAsync(
            "INSERT INTO PecaPeriodoStatus (IdPeca, IdPeriodo, IdPedido, Status) VALUES (@p0, @p1, @p2, 1)", peca, c.Periodos[periodo], c.Pedido);
    }

    private static async Task PedidoNoPeriodoAsync(Cenario c, int periodo, StatusPedidoEnum status)
    {
        var id = await PedidoAsync(c.Campanha, $"RP-X{c.Periodos[periodo]}", status);
        using var ctx = new VeiculandoDataContext();
        await ctx.Database.ExecuteSqlCommandAsync("UPDATE dbo.Pedido SET IdPeriodo = @p0 WHERE Id = @p1", c.Periodos[periodo], id);
    }

    private static async Task PrecoAsync(int peca, int periodo, decimal valor)
    {
        using var ctx = new VeiculandoDataContext();
        ctx.Set<Veiculando.Domain.Entities.PecaPeriodoValor>().Add(new Veiculando.Domain.Entities.PecaPeriodoValor(
            await ctx.Pecas.SingleAsync(p => p.Id == peca), await ctx.Periodos.SingleAsync(p => p.Id == periodo), valor,
            await ctx.Usuarios.SingleAsync(u => u.Id == 1)));
        await ctx.SaveChangesAsync();
    }

    private static async Task<JsonElement> CotarAsync(Cenario c, string[] periodos)
    {
        var r = await c.App.PostAsJsonAsync($"{c.Rota}/cotacao", new { periodos });
        var corpo = await r.Content.ReadAsStringAsync();
        r.StatusCode.Should().Be(HttpStatusCode.OK, corpo);
        return JsonDocument.Parse(corpo).RootElement.Clone();
    }

    private static async Task<JsonElement> ConfirmarAsync(Cenario c, Guid[] quoteIds, string chave)
    {
        var r = await EnviarAsync(c.App, c.Rota, quoteIds, chave);
        var corpo = await r.Content.ReadAsStringAsync();
        r.StatusCode.Should().Be(HttpStatusCode.OK, corpo);
        return JsonDocument.Parse(corpo).RootElement.Clone();
    }

    private static Task<HttpResponseMessage> EnviarAsync(HttpClient app, string rota, Guid[] quoteIds, string chave)
    {
        var pedido = new HttpRequestMessage(HttpMethod.Post, rota)
            { Content = JsonContent.Create(new { quoteIds, termsAccepted = true, termsVersion = "1.0" }) };
        if (chave != null) pedido.Headers.Add("Idempotency-Key", chave);
        return app.SendAsync(pedido);
    }

    private static Guid[] Ids(JsonElement cotacao) =>
        cotacao.GetProperty("cotacoes").EnumerateArray().Select(q => q.GetProperty("quoteId").GetGuid()).ToArray();

    private static string[] Pedidos(JsonElement confirmacao) => confirmacao.GetProperty("resultados").EnumerateArray()
        .SelectMany(r => r.GetProperty("pedidos").EnumerateArray()).Select(p => p.GetString()).ToArray();
}
