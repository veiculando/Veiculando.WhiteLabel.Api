using System.Data.Entity;
using System.Net;
using System.Net.Http.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Veiculando.Data.Contexts;
using Veiculando.Domain.Entities.WhiteLabel;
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
