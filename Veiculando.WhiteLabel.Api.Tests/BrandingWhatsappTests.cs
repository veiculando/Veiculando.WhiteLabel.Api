using System.Data.Entity;
using System.Net;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using FluentAssertions;
using Veiculando.Data.Contexts;
using Veiculando.WhiteLabel.Api.Middleware;
using Veiculando.WhiteLabel.Api.Tests.Infrastructure;
using Xunit;

namespace Veiculando.WhiteLabel.Api.Tests;

/// <summary>
/// VEI-SUP-82: o botão Suporte do App abre o WhatsApp da exibidora, vindo do celular da afiliada.
/// </summary>
public class BrandingWhatsappNormalizacaoTests
{
    [Theory]
    [InlineData("(11)944774353", "5511944774353")] // formato real da afiliada 13 em produção
    [InlineData("11 94477-4353", "5511944774353")]
    [InlineData("+55 (11) 94477-4353", "5511944774353")]
    [InlineData("011944774353", "5511944774353")]
    [InlineData("(12) 9642-2200", "551296422200")]
    [InlineData("944774353", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Normaliza_celular_para_wa_me(string? celular, string? esperado) =>
        WlBrandingPublico.NormalizarWhatsapp(celular).Should().Be(esperado);
}

[Collection(DatabaseCollection.Nome)]
public class BrandingWhatsappTests
{
    private readonly SqlServerFixture _db;

    public BrandingWhatsappTests(SqlServerFixture db) => _db = db;

    [Fact]
    public async Task Branding_expoe_whatsapp_do_celular_da_afiliada()
    {
        const int afiliada = 9691;
        using var factory = await CriarAsync(afiliada, "(11)944774353");

        var branding = await BrandingAsync(factory);

        branding["whatsapp"]!.GetValue<string>().Should().Be("5511944774353");
    }

    [Fact]
    public async Task Branding_sem_celular_devolve_whatsapp_nulo()
    {
        const int afiliada = 9692;
        using var factory = await CriarAsync(afiliada, null);

        var branding = await BrandingAsync(factory);

        branding["whatsapp"].Should().BeNull();
        branding["nomeExibicao"]!.GetValue<string>().Should().Be($"Exibidora {afiliada}");
    }

    private async Task<WlApiFactory> CriarAsync(int afiliada, string? celular)
    {
        var host = $"wpp-{afiliada}.teste";
        await Seed.DominioAsync(afiliada, host, ativo: true);
        await Seed.BrandingAsync(afiliada, $"Exibidora {afiliada}", "https://cdn.teste/logo.svg", "#112233");
        using (var ctx = new VeiculandoDataContext())
            await ctx.Database.ExecuteSqlCommandAsync("UPDATE Afiliada SET Celular = @p0 WHERE Id = @p1", (object?)celular ?? System.DBNull.Value, afiliada);
        return new WlApiFactory(_db, afiliada, host);
    }

    private static async Task<JsonNode> BrandingAsync(WlApiFactory factory)
    {
        using var client = factory.ClienteAnonimo();
        var resposta = await client.GetAsync("/api/wl/config/branding");
        resposta.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonNode.Parse(await resposta.Content.ReadAsStringAsync())!;
    }
}
