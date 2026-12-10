using System.Net;
using System.Threading.Tasks;
using FluentAssertions;
using Veiculando.WhiteLabel.Api.Tests.Infrastructure;
using Xunit;

namespace Veiculando.WhiteLabel.Api.Tests;

/// <summary>
/// VEI-SUP-30 — GET /api/wl/kyc/analises/{id} respondia 500 para qualquer id.
/// </summary>
[Collection(DatabaseCollection.Nome)]
public sealed class KycDetalheTests
{
    private readonly SqlServerFixture _db;
    public KycDetalheTests(SqlServerFixture db) => _db = db;

    [Fact]
    public async Task Detalhe_de_id_inexistente_responde_404()
    {
        const int tenant = 7900;
        await Seed.OperadorAsync(tenant, "kyc-detalhe-7900@exemplo.com", new[] { "ClienteGerenciar" });
        using var factory = new WlApiFactory(_db, tenant);
        using var cliente = await factory.ClienteAutenticadoAsync("kyc-detalhe-7900@exemplo.com", Seed.SenhaPadrao);

        var resposta = await cliente.GetAsync("/api/wl/kyc/analises/999999");

        resposta.StatusCode.Should().Be(HttpStatusCode.NotFound, await resposta.Content.ReadAsStringAsync());
    }
}
