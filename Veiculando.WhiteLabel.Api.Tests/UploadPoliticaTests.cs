using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Veiculando.WhiteLabel.Api.Tests.Infrastructure;
using Xunit;

namespace Veiculando.WhiteLabel.Api.Tests;

/// <summary>VEI-RD-156e: as telas leem a PoliticaUpload do Core por esta rota, sem login.</summary>
[Collection(DatabaseCollection.Nome)]
public sealed class UploadPoliticaTests
{
    private readonly SqlServerFixture _db;
    public UploadPoliticaTests(SqlServerFixture db) => _db = db;

    [Fact]
    public async Task Devolve_formatos_e_limite_de_cada_tipo()
    {
        const int tenant = 9390;
        using var factory = new WlApiFactory(_db, tenant);
        using var client = factory.ClienteAnonimo();

        var resposta = await client.GetAsync("/api/wl/uploads/politica");
        resposta.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await resposta.Content.ReadAsStringAsync());
        var regras = json.RootElement.EnumerateArray().ToDictionary(r => r.GetProperty("tipo").GetString());

        regras.Keys.Should().BeEquivalentTo("foto-peca", "checking", "arte-final", "documento");
        regras["arte-final"].GetProperty("aceita").GetString().Should().Be(".pdf,.mp4");
        regras["foto-peca"].GetProperty("formatos").GetString().Should().Be("JPG, PNG ou WEBP");
        regras["documento"].GetProperty("limiteMb").GetInt32().Should().Be(10);
        regras["checking"].GetProperty("tiposMime").EnumerateArray().Select(t => t.GetString())
            .Should().Contain("image/webp");
    }
}
