using System;
using System.Data.Entity;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Veiculando.Data.Contexts;
using Veiculando.Domain.Entities.WhiteLabel;
using Veiculando.WhiteLabel.Api.Tests.Infrastructure;
using Xunit;

namespace Veiculando.WhiteLabel.Api.Tests;

/// <summary>
/// Minhas Campanhas do App (VEI-RD-45i/j). A CAMP1 do seed é compartilhada entre
/// exibidoras: o pedido de uma não pode aparecer, nem somar, na outra.
/// </summary>
[Collection(DatabaseCollection.Nome)]
public sealed class AppCampaignsTests
{
    private readonly SqlServerFixture _db;
    public AppCampaignsTests(SqlServerFixture db) => _db = db;

    [Fact]
    public async Task Minhas_campanhas_exige_KYC_aprovado()
    {
        const int tenant = 8931;
        const string email = "campanhas-8931@exemplo.com";
        await PrepareAsync(tenant, email, "P-CMP-8931", 8931);
        using var factory = new WlApiFactory(_db, tenant);
        using var client = await AppClientAsync(factory, email);

        (await client.GetAsync("/api/wl/app/campaigns")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync("/api/wl/app/campaigns/CAMP1")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Painel_e_detalhe_mostram_so_pedidos_da_propria_exibidora()
    {
        const int tenant = 8930;
        const int outro = 8932;
        const string email = "campanhas-8930@exemplo.com";
        const string emailOutro = "campanhas-8932@exemplo.com";

        // Outra exibidora faz pedido na mesma CAMP1 antes.
        var pecaOutro = await PrepareAsync(outro, emailOutro, "P-CMP-8932", 8932);
        await ApproveAsync(outro, emailOutro);
        using (var factoryOutro = new WlApiFactory(_db, outro))
        using (var clientOutro = await AppClientAsync(factoryOutro, emailOutro))
            await OrderAsync(clientOutro, pecaOutro, "APP8932", "campanhas-8932");

        var peca = await PrepareAsync(tenant, email, "P-CMP-8930", 8930);
        await ApproveAsync(tenant, email);
        using var factory = new WlApiFactory(_db, tenant);
        using var client = await AppClientAsync(factory, email);
        await OrderAsync(client, peca, "APP8930", "campanhas-8930");

        // O seed da reserva também gera pedido Solicitado na CAMP1 com a peça da exibidora:
        // os dois são dela. Os da 8932 (seed + compra) ficam de fora.
        decimal total, global;
        using (var ctx = new VeiculandoDataContext())
        {
            var itens = ctx.Pedidos.Where(p => p.IdCampanha == 1 && p.Status == Veiculando.Domain.Enums.StatusPedidoEnum.Solicitado)
                .SelectMany(p => p.Itens);
            total = await itens.Where(i => i.Peca.Local.IdAfiliada == tenant).SumAsync(i => i.ValorBruto);
            global = await itens.SumAsync(i => i.ValorBruto);
        }
        global.Should().BeGreaterThan(total, "o cenário precisa ter pedido de outra exibidora na mesma campanha");

        var list = await client.GetAsync("/api/wl/app/campaigns");
        list.StatusCode.Should().Be(HttpStatusCode.OK, await list.Content.ReadAsStringAsync());
        using var listJson = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var camp = listJson.RootElement.EnumerateArray().Single(c => c.GetProperty("codigo").GetString() == "CAMP1");
        camp.GetProperty("pedidosPendentes").GetDecimal().Should().Be(total, "o pedido da outra exibidora não soma aqui");
        camp.GetProperty("pedidosConfirmados").GetDecimal().Should().Be(0);
        camp.GetProperty("status").GetString().Should().NotBeNullOrEmpty();
        camp.GetProperty("anunciante").GetProperty("nome").GetString().Should().NotBeNullOrEmpty();

        var detail = await client.GetAsync("/api/wl/app/campaigns/CAMP1");
        detail.StatusCode.Should().Be(HttpStatusCode.OK, await detail.Content.ReadAsStringAsync());
        using var detailJson = JsonDocument.Parse(await detail.Content.ReadAsStringAsync());
        var root = detailJson.RootElement;
        var pedidos = root.GetProperty("pedidos").EnumerateArray().ToList();
        pedidos.Should().HaveCount(2, "o pedido do seed e o da compra");
        pedidos.Should().OnlyContain(p => p.GetProperty("status").GetString() == "Solicitado");
        pedidos.Sum(p => p.GetProperty("valor").GetDecimal()).Should().Be(total);
        root.GetProperty("pedidosPendentes").GetDecimal().Should().Be(total);
        root.GetProperty("totalPecas").GetInt32().Should().Be(2);
        root.GetProperty("pecasPublicadas").GetInt32().Should().Be(0);

        // Campanha inexistente e campanha fora do escopo respondem igual: 404.
        (await client.GetAsync("/api/wl/app/campaigns/NAO-EXISTE")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        using (var ctx = new VeiculandoDataContext())
            await ctx.Database.ExecuteSqlCommandAsync(
                "UPDATE dbo.AfiliadaCliente SET Status = 0 WHERE IdAfiliada = @p0 AND IdCliente = 1", tenant);
        (await client.GetAsync("/api/wl/app/campaigns/CAMP1")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var afterUnlink = JsonDocument.Parse(await (await client.GetAsync("/api/wl/app/campaigns")).Content.ReadAsStringAsync());
        afterUnlink.RootElement.EnumerateArray().Should().NotContain(c => c.GetProperty("codigo").GetString() == "CAMP1");
    }

    [Fact]
    public async Task Pedido_detalhe_soma_so_itens_da_exibidora_e_respeita_o_escopo()
    {
        // VEI-RD-69a/b/e.
        const int tenant = 9383;
        const int outro = 9384;
        const string email = "pedido-9383@exemplo.com";
        const string emailOutro = "pedido-9384@exemplo.com";

        var pecaOutro = await PrepareAsync(outro, emailOutro, "P-PED-9384", 9384);
        await ApproveAsync(outro, emailOutro);
        using (var factoryOutro = new WlApiFactory(_db, outro))
        using (var clientOutro = await AppClientAsync(factoryOutro, emailOutro))
            await OrderAsync(clientOutro, pecaOutro, "APP9384", "pedido-9384");

        var peca = await PrepareAsync(tenant, email, "P-PED-9383", 9383);
        await ApproveAsync(tenant, email);
        using var factory = new WlApiFactory(_db, tenant);
        using var client = await AppClientAsync(factory, email);
        await OrderAsync(client, peca, "APP9383", "pedido-9383");

        using var detailJson = JsonDocument.Parse(await client.GetStringAsync("/api/wl/app/campaigns/CAMP1"));
        var codigos = detailJson.RootElement.GetProperty("pedidos").EnumerateArray().Select(p => p.GetProperty("codigo").GetString()!).ToList();
        codigos.Should().NotBeEmpty();

        foreach (var codigo in codigos)
        {
            decimal tabela, bruto, comissao, liquido;
            int itens;
            using (var ctx = new VeiculandoDataContext())
            {
                var doPedido = ctx.PedidoItens.Where(i => i.Pedido.Codigo == codigo && i.Pedido.IdCampanha == 1
                    && i.Peca.Local.IdAfiliada == tenant && i.Status != Veiculando.Domain.Enums.StatusPedidoItemEnum.Deletado);
                itens = await doPedido.CountAsync();
                tabela = await doPedido.SumAsync(i => i.ValorTabela);
                bruto = await doPedido.SumAsync(i => i.ValorBruto);
                comissao = await doPedido.SumAsync(i => i.ValorComissaoAgencia);
                liquido = await doPedido.SumAsync(i => i.ValorLiquidoAnunciante);
            }

            var resposta = await client.GetAsync($"/api/wl/app/campaigns/CAMP1/pedidos/{codigo}");
            resposta.StatusCode.Should().Be(HttpStatusCode.OK, await resposta.Content.ReadAsStringAsync());
            using var json = JsonDocument.Parse(await resposta.Content.ReadAsStringAsync());
            var root = json.RootElement;
            root.GetProperty("codigo").GetString().Should().Be(codigo);
            root.GetProperty("campanha").GetProperty("codigo").GetString().Should().Be("CAMP1");
            var fin = root.GetProperty("financeiro");
            fin.GetProperty("valorTabela").GetDecimal().Should().Be(tabela);
            fin.GetProperty("valorBruto").GetDecimal().Should().Be(bruto);
            fin.GetProperty("comissaoAgencia").GetDecimal().Should().Be(comissao);
            fin.GetProperty("valorLiquidoVeiculacao").GetDecimal().Should().Be(liquido);
            fin.GetProperty("valorLiquidoVeiculacao").GetDecimal().Should().Be(bruto - comissao, "o card mostra Bruto − Comissão, não o repasse da exibidora");
            var exec = root.GetProperty("execucao");
            exec.GetProperty("budget").GetDecimal().Should().Be(bruto);
            (exec.GetProperty("confirmadas").GetProperty("valor").GetDecimal() + exec.GetProperty("emAberto").GetProperty("valor").GetDecimal())
                .Should().Be(bruto);
            root.GetProperty("itens").GetArrayLength().Should().Be(itens);
            root.GetProperty("itens").EnumerateArray().Should().OnlyContain(i => i.GetProperty("codigo").GetString() == "P-PED-9383");
        }

        // Pedido de outra campanha ou inexistente: 404.
        (await client.GetAsync("/api/wl/app/campaigns/CAMP1/pedidos/NAO-EXISTE")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync($"/api/wl/app/campaigns/NAO-EXISTE/pedidos/{codigos[0]}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Detalhe_traz_desconto_comissao_e_ultima_atualizacao_do_pedido()
    {
        // VEI-RD-196c: subtítulos dos cards de valores e coluna "Última atualização" do Figma.
        const int tenant = 9385;
        const string email = "valores-9385@exemplo.com";
        var peca = await PrepareAsync(tenant, email, "P-VAL-9385", 9385);
        await ApproveAsync(tenant, email);
        using var factory = new WlApiFactory(_db, tenant);
        using var client = await AppClientAsync(factory, email);
        await OrderAsync(client, peca, "APP9385", "valores-9385");

        // Itens desta exibidora com tabela 1.000, desconto 120 (12%) e comissão 50 cada.
        using (var ctx = new VeiculandoDataContext())
            await ctx.Database.ExecuteSqlCommandAsync(@"
UPDATE i SET ValorTabela = 1000, ValorDescontoNegociado = 120, ValorComissaoAgencia = 50
FROM dbo.PedidoItem i JOIN dbo.Peca pc ON pc.Id = i.IdPeca JOIN dbo.Local l ON l.Id = pc.IdLocal
JOIN dbo.Pedido p ON p.Id = i.IdPedido
WHERE l.IdAfiliada = @p0 AND p.IdCampanha = 1;", tenant);

        // Só pedidos Solicitados (pendentes): desconto já conta, comissão ainda não.
        using (var json = JsonDocument.Parse(await client.GetStringAsync("/api/wl/app/campaigns/CAMP1")))
        {
            var root = json.RootElement;
            root.GetProperty("descontoNegociadoPercentual").GetDecimal().Should().Be(12m);
            root.GetProperty("comissaoAgencia").ValueKind.Should().Be(JsonValueKind.Null, "comissão é dos pedidos confirmados");
        }

        // Um pedido confirmado: a comissão dos itens dele aparece; a data vem do pedido, em UTC.
        string confirmado;
        int itensConfirmados;
        DateTime atualizacao;
        using (var ctx = new VeiculandoDataContext())
        {
            var pedido = await ctx.Pedidos.Where(p => p.IdCampanha == 1 && p.Itens.Any(i => i.Peca.Local.IdAfiliada == tenant))
                .OrderBy(p => p.Id).FirstAsync();
            confirmado = pedido.Codigo;
            await ctx.Database.ExecuteSqlCommandAsync(
                "UPDATE dbo.Pedido SET Status = 1, DataAtualizacao = '2026-07-20T13:45:00' WHERE Id = @p0", pedido.Id);
            itensConfirmados = await ctx.PedidoItens.CountAsync(i => i.IdPedido == pedido.Id && i.Peca.Local.IdAfiliada == tenant
                && i.Status != Veiculando.Domain.Enums.StatusPedidoItemEnum.Deletado);
            atualizacao = new DateTime(2026, 7, 20, 13, 45, 0, DateTimeKind.Utc);
        }

        using (var json = JsonDocument.Parse(await client.GetStringAsync("/api/wl/app/campaigns/CAMP1")))
        {
            var root = json.RootElement;
            root.GetProperty("comissaoAgencia").GetDecimal().Should().Be(50m * itensConfirmados);
            root.GetProperty("descontoNegociadoPercentual").GetDecimal().Should().Be(12m);
            var linha = root.GetProperty("pedidos").EnumerateArray().Single(p => p.GetProperty("codigo").GetString() == confirmado);
            var texto = linha.GetProperty("ultimaAtualizacao").GetString()!;
            texto.Should().EndWith("Z", "o App converte para o fuso de quem vê");
            DateTime.Parse(texto, null, System.Globalization.DateTimeStyles.AdjustToUniversal).Should().Be(atualizacao);
        }
    }

    private static async Task OrderAsync(HttpClient client, int piece, string period, string key)
    {
        var quoteResponse = await client.PostAsJsonAsync("/api/wl/app/checkout/quote",
            new { pieceIds = new[] { piece }, campaignId = 1, periodCode = period });
        quoteResponse.StatusCode.Should().Be(HttpStatusCode.OK, await quoteResponse.Content.ReadAsStringAsync());
        var quote = await quoteResponse.Content.ReadFromJsonAsync<QuoteResponse>();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/wl/app/checkout/orders")
        {
            Content = JsonContent.Create(new { quoteId = quote.QuoteId, termsAccepted = true, termsVersion = "aurum-v1" })
        };
        request.Headers.Add("Idempotency-Key", key);
        var order = await client.SendAsync(request);
        order.StatusCode.Should().Be(HttpStatusCode.OK, await order.Content.ReadAsStringAsync());
    }

    internal static async Task<int> PrepareAsync(int tenant, string email, string pieceCode, int periodId)
    {
        var local = await Seed.LocalAsync(tenant, $"CMP{tenant}");
        var piece = await Seed.PecaAsync(local, pieceCode);
        await Seed.ReservaAsync(tenant, $"CMP-{tenant}", piece);
        await Seed.AnuncianteAsync(tenant, email, "00000000000191");
        using var ctx = new VeiculandoDataContext();
        await ctx.Database.ExecuteSqlCommandAsync(@"
UPDATE dbo.UsuarioAnunciante SET IdAgencia = 1 WHERE Id = 1;
IF NOT EXISTS (SELECT 1 FROM dbo.AfiliadaCliente WHERE IdAfiliada = @p0 AND IdCliente = 1)
    INSERT dbo.AfiliadaCliente (IdAfiliada, IdCliente, FonteOrigem, Status, DataVinculo,
        DataCadastro, DataAtualizacao, StatusExibicao)
    VALUES (@p0, 1, 1, 1, GETUTCDATE(), GETUTCDATE(), GETUTCDATE(), 1);
SET IDENTITY_INSERT dbo.Periodo ON;
INSERT dbo.Periodo (Id, Codigo, Periodicidade, DataInicio, DataFim, StatusExibicao)
VALUES (@p1, @p2, 0, DATEADD(day, 1, GETUTCDATE()), DATEADD(day, 8, GETUTCDATE()), 1);
SET IDENTITY_INSERT dbo.Periodo OFF;", tenant, periodId, $"APP{periodId}");
        return piece;
    }

    internal static async Task ApproveAsync(int tenant, string email)
    {
        using var ctx = new VeiculandoDataContext();
        var user = await ctx.WlUsuariosAnunciante.SingleAsync(u => u.AfiliadaId == tenant && u.Email.Endereco == email);
        var onboarding = new WlAppOnboarding(user);
        onboarding.SalvarRascunho("pj", "00000000000191", "{}", 4);
        onboarding.ReivindicarDocumento("00000000000191");
        onboarding.Enviar();
        onboarding.Transicionar(WlAppKycStatus.EmAnalise, null);
        onboarding.Transicionar(WlAppKycStatus.Aprovado, null);
        ctx.WlAppOnboardings.Add(onboarding);
        await ctx.SaveChangesAsync();
    }

    internal static async Task<HttpClient> AppClientAsync(WlApiFactory factory, string email)
    {
        var client = factory.ClienteAnonimo();
        var response = await client.PostAsJsonAsync("/api/wl/app/auth/login", new { email, password = Seed.SenhaPadrao });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var login = await response.Content.ReadFromJsonAsync<LoginResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
        return client;
    }

    private sealed record LoginResponse(string Token);
    private sealed record QuoteResponse(Guid QuoteId, decimal Total);
}
