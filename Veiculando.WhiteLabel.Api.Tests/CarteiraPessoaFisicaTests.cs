using System;
using System.Data.Entity;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Veiculando.Data.Contexts;
using Veiculando.Domain.Entities.WhiteLabel;
using Veiculando.Domain.Enums;
using Veiculando.WhiteLabel.Api.Tests.Infrastructure;
using Xunit;
using static Veiculando.WhiteLabel.Api.Tests.ProspeccaoCarteiraTests;

namespace Veiculando.WhiteLabel.Api.Tests;

/// <summary>
/// VEI-SUP-78: a carteira cadastra cliente pessoa física por CPF, só com nome completo,
/// e envia para análise apenas com o documento com foto do titular.
/// </summary>
[Collection(DatabaseCollection.Nome)]
public class CarteiraPessoaFisicaTests
{
    private readonly SqlServerFixture _db;

    public CarteiraPessoaFisicaTests(SqlServerFixture db) => _db = db;

    private static object DadosPf(string cpf, string nome = "Ana Souza") => new
    {
        cnpj = cpf, razaoSocial = nome, telefone = "(11)944774353",
        logradouro = "Rua A", numero = "10", bairro = "Centro", cep = "12000-000", cidade = "Taubaté", uf = "SP",
        inscricaoEstadual = "123", inscricaoMunicipal = "456"
    };

    [Fact]
    public async Task Cadastra_pf_com_cpf_mascarado_e_envia_so_com_documento_do_titular()
    {
        const int tenant = 8978;
        await PrepararAfiliadaAsync(tenant);
        using var factory = new WlApiFactory(_db, tenant);
        var (app, _) = await AbrirCarteiraAsync(factory, tenant, "pf-ana");

        // Nome curto (menos de 10 letras) e CPF com máscara, como chega da tela.
        var r = await app.PostAsJsonAsync("/api/wl/app/prospeccao/carteira", DadosPf("529.982.247-25"));
        r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        var c = (await r.Content.ReadFromJsonAsync<Cadastro>())!;

        using (var ctx = new VeiculandoDataContext())
        {
            var cliente = await ctx.Clientes.SingleAsync(x => x.Id == c.ClienteId);
            cliente.Cnpj.Numero.Should().Be("52998224725");
            cliente.Nome.Should().Be("Ana Souza");
            cliente.RazaoSocial.Should().Be("Ana Souza");
            cliente.InscricaoEstadual.Should().BeNull("PF não tem inscrição estadual");
        }

        (await AnexarAsync(app, c.Id, WlCarteiraDocumento.TipoResponsavel)).StatusCode.Should().Be(HttpStatusCode.OK);
        var enviado = await app.PostAsync($"/api/wl/app/prospeccao/carteira/{c.Id}/enviar", null);
        enviado.StatusCode.Should().Be(HttpStatusCode.OK, await enviado.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// O fluxo inteiro com CPF: o gestor aprova, a vendedora cria campanha e pedido em nome do
    /// cliente e, com a reserva confirmada, aprova o pedido e nasce o PI.
    /// </summary>
    [Fact]
    public async Task Cliente_pf_aprovado_compra_ate_virar_PI()
    {
        const int tenant = 9380;
        await PrepararAfiliadaAsync(tenant);
        using var factory = new WlApiFactory(_db, tenant);
        var (app, _) = await AbrirCarteiraAsync(factory, tenant, "pf-aprova");
        var r = await app.PostAsJsonAsync("/api/wl/app/prospeccao/carteira", DadosPf("111.444.777-35", nome: "Ana Souza Lima"));
        r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        var c = (await r.Content.ReadFromJsonAsync<Cadastro>())!;
        (await AnexarAsync(app, c.Id, WlCarteiraDocumento.TipoResponsavel)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await app.PostAsync($"/api/wl/app/prospeccao/carteira/{c.Id}/enviar", null)).StatusCode.Should().Be(HttpStatusCode.OK);

        using var gestor = await CarteiraReviewTests.GestorAsync(factory, tenant);
        var aprovado = await gestor.PostAsync($"/api/wl/kyc/app/carteira/{c.Id}/aprovar", null);
        aprovado.StatusCode.Should().Be(HttpStatusCode.OK, await aprovado.Content.ReadAsStringAsync());

        int peca;
        using (var ctx = new VeiculandoDataContext())
        {
            peca = await ctx.Pecas.Where(x => x.Local.IdAfiliada == tenant).Select(x => x.Id).FirstAsync();
            await ctx.Database.ExecuteSqlCommandAsync(@"INSERT dbo.Periodo (Codigo, Periodicidade, DataInicio, DataFim, StatusExibicao)
VALUES ('APP9380', 0, DATEADD(day, 1, GETUTCDATE()), DATEADD(day, 8, GETUTCDATE()), 1);");
        }
        var campanha = await app.PostAsJsonAsync("/api/wl/app/checkout/context/campaigns", new
        {
            clientId = c.ClienteId, name = "Campanha PF", product = "Produto",
            startDate = DateTime.UtcNow.Date, endDate = DateTime.UtcNow.Date.AddDays(30)
        });
        campanha.StatusCode.Should().Be(HttpStatusCode.Created, await campanha.Content.ReadAsStringAsync());
        var criada = JsonDocument.Parse(await campanha.Content.ReadAsStringAsync()).RootElement;
        var codigo = criada.GetProperty("code").GetString();
        var cotacao = await app.PostAsJsonAsync("/api/wl/app/checkout/quote",
            new { pieceIds = new[] { peca }, campaignId = criada.GetProperty("id").GetInt32(), periodCode = "APP9380" });
        cotacao.StatusCode.Should().Be(HttpStatusCode.OK, await cotacao.Content.ReadAsStringAsync());
        using var compra = new HttpRequestMessage(HttpMethod.Post, "/api/wl/app/checkout/orders")
        {
            Content = JsonContent.Create(new
            {
                quoteId = JsonDocument.Parse(await cotacao.Content.ReadAsStringAsync()).RootElement.GetProperty("quoteId").GetGuid(),
                termsAccepted = true, termsVersion = "aurum-v1"
            })
        };
        compra.Headers.Add("Idempotency-Key", "pf-9380");
        var pedido = await app.SendAsync(compra);
        pedido.StatusCode.Should().Be(HttpStatusCode.OK, await pedido.Content.ReadAsStringAsync());

        var detalhe = JsonDocument.Parse(await app.GetStringAsync($"/api/wl/app/campaigns/{codigo}")).RootElement;
        detalhe.GetProperty("anunciante").GetProperty("cnpj").GetString().Should().Be("11144477735");
        var linha = detalhe.GetProperty("pedidos").EnumerateArray().Single();
        linha.GetProperty("itens").GetArrayLength().Should().Be(1);
        var codigoPedido = linha.GetProperty("codigo").GetString();

        // A confirmação da exibidora passa pelo Core remoto; aqui só o estado que ela deixa.
        using (var ctx = new VeiculandoDataContext())
            await ctx.Database.ExecuteSqlCommandAsync(@"UPDATE dbo.Pedido SET Status = @p1 WHERE Codigo = @p0;
UPDATE i SET Status = @p2 FROM dbo.PedidoItem i JOIN dbo.Pedido p ON p.Id = i.IdPedido WHERE p.Codigo = @p0;",
                codigoPedido, (int)StatusPedidoEnum.Confirmado, (int)StatusPedidoItemEnum.Reservado);
        var pi = await app.PostAsync($"/api/wl/app/campaigns/{codigo}/pedidos/{codigoPedido}/aprovar", null);
        pi.StatusCode.Should().Be(HttpStatusCode.OK, await pi.Content.ReadAsStringAsync());
        JsonDocument.Parse(await pi.Content.ReadAsStringAsync()).RootElement.GetProperty("pedidosInsercao").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task Pf_sem_documento_do_titular_nao_vai_para_analise_e_cpf_invalido_e_recusado()
    {
        const int tenant = 8979;
        await PrepararAfiliadaAsync(tenant);
        using var factory = new WlApiFactory(_db, tenant);
        var (app, _) = await AbrirCarteiraAsync(factory, tenant, "pf-bia");

        var invalido = await app.PostAsJsonAsync("/api/wl/app/prospeccao/carteira", DadosPf("111.111.111-11"));
        invalido.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await invalido.Content.ReadAsStringAsync()).Should().Contain("CPF ou CNPJ");

        var semNome = await app.PostAsJsonAsync("/api/wl/app/prospeccao/carteira", DadosPf("52998224725", nome: " "));
        semNome.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var r = await app.PostAsJsonAsync("/api/wl/app/prospeccao/carteira", DadosPf("52998224725"));
        r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        var c = (await r.Content.ReadFromJsonAsync<Cadastro>())!;

        var semDoc = await app.PostAsync($"/api/wl/app/prospeccao/carteira/{c.Id}/enviar", null);
        semDoc.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await semDoc.Content.ReadAsStringAsync()).Should().Contain("RG ou CNH");
    }
}
